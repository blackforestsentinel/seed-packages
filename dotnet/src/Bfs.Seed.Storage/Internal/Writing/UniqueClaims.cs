using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// The claim rows behind unique indexes of scope Global (I-10 to I-16). A claim names the record that has the value or is
/// about to get it. Whoever relies on a claim has written it, so its ETag tells whether somebody else does too. A
/// write that joins the claim of another one marks it as shared, and takes that back if it fails. Nobody can know when the last
/// of several is done, so a claim that stays shared is not released but times out.
/// </summary>
internal sealed class UniqueClaims(StorageCore core)
{
    private const int Attempts = 5;

    /// <summary>Claims a value for a record and adds the claim to <paramref name="held"/>, also if the answer got lost.</summary>
    /// <exception cref="UniqueConstraintException">another record has or claims the value</exception>
    public async Task AcquireAsync(RecordId record, IndexModel index, object value, string token, List<UniqueClaim> held, CancellationToken cancellationToken)
    {
        var table = record.Model.Table;
        var partition = index.ClaimPartition(value);
        var isMine = false;
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var existing = attempt == 0 ? null : await core.Backend.GetRowAsync(table, partition, LibraryKeys.ClaimRow, cancellationToken);
            if (existing is not null)
            {
                var age = core.Now - ClaimedAt(existing);
                var expired = age >= core.Options.ClaimTimeout;
                if (Owner(existing) == (record.PartitionKey, record.RowKey))
                {
                    // A young claim may belong to another write of this record that is still running and relies on it.
                    isMine = expired || Token(existing) == token && !IsShared(existing);
                }
                else if (!expired || await OwnerHasValueAsync(record.Model, index, existing, value, cancellationToken))
                {
                    throw new UniqueConstraintException(index.Name, table, record.PartitionKey, record.RowKey);
                }
                else
                {
                    isMine = true;
                }
            }

            if (await TryWriteAsync(record, index, value, existing?.ETag, existing is null || isMine ? null : existing, token, held, cancellationToken))
                return;
        }

        throw new UniqueConstraintException(index.Name, table, record.PartitionKey, record.RowKey);
    }

    /// <summary>Renews a claim shortly before the record is committed (I-11).</summary>
    /// <exception cref="UniqueConstraintException">it was taken over</exception>
    public async Task RenewAsync(RecordId record, UniqueClaim claim, string token, List<UniqueClaim> held, CancellationToken cancellationToken)
    {
        if (!await TryWriteAsync(record, claim.Index, claim.Value, claim.ETag, claim.Joined, token, held, cancellationToken))
            await AcquireAsync(record, claim.Index, claim.Value, token, held, cancellationToken);
    }

    private async Task<bool> TryWriteAsync(
        RecordId record, IndexModel index, object value, ETag? replaced, TableRow? joined, string token, List<UniqueClaim> held, CancellationToken cancellationToken)
    {
        var table = record.Model.Table;
        var partition = index.ClaimPartition(value);
        var now = core.Now;
        var columns = Columns(record.PartitionKey, record.RowKey, now, token);
        if (joined is not null)
            columns[LibraryKeys.ClaimIsShared] = true;
        var operation = new RowOperation(replaced is null ? RowOperationKind.Insert : RowOperationKind.Replace, partition, LibraryKeys.ClaimRow, columns, replaced);
        try
        {
            if (await core.TryExecuteAsync(table, operation, cancellationToken) is not { } etag)
                return false;
            Hold(etag);
            return true;
        }
        catch
        {
            if (await Quietly.GetAsync(() => core.Backend.GetRowAsync(table, partition, LibraryKeys.ClaimRow)) is { } written && Token(written) == token)
                Hold(written.ETag);
            throw;
        }

        void Hold(ETag etag)
        {
            held.RemoveAll(c => c.Partition == partition);
            held.Add(new UniqueClaim(index, value, partition, etag, now, joined));
        }
    }

    /// <summary>Claims a value the record has without a claim, and gives it back if the record has changed in the meantime.</summary>
    /// <exception cref="UniqueConstraintException">another record has or claims the value</exception>
    public async Task RestoreAsync(RecordId record, IndexModel index, object value, string token, CancellationToken cancellationToken)
    {
        var held = new List<UniqueClaim>();
        try
        {
            await AcquireAsync(record, index, value, token, held, cancellationToken);
        }
        catch (UniqueConstraintException)
        {
            if (await StillHasValueAsync())
                throw;
            return;
        }

        if (!await StillHasValueAsync())
            await ReleaseAsync(record.Model.Table, held[0]);

        async Task<bool> StillHasValueAsync() =>
            await core.Units.ReadAsync(
                record.Model.Table, record.PartitionKey,
                () => core.Backend.GetRowAsync(record.Model.Table, record.PartitionKey, record.RowKey, cancellationToken), cancellationToken) is { } row
            && await core.Mapper.LoadAsync(record.Model, row, index.Parts.Contains, cancellationToken) is { } now
            && HasValue(record.Model, index, now, value);
    }

    /// <summary>
    /// The claim of a value the record is about to give up, for <see cref="ReleaseAsync"/>; null if it may belong to somebody
    /// else. It must be read before the record is written: afterwards it could already be the renewed claim of a write that
    /// gives the value back to the record.
    /// </summary>
    public async Task<UniqueClaim?> FindOwnAsync(RecordId record, ETag version, IndexModel index, object value, CancellationToken cancellationToken)
    {
        var table = record.Model.Table;
        var partition = index.ClaimPartition(value);
        var row = await core.Backend.GetRowAsync(table, partition, LibraryKeys.ClaimRow, cancellationToken);
        if (row is null || Owner(row) != (record.PartitionKey, record.RowKey))
            return null;

        if (core.Now - ClaimedAt(row) < core.Options.ClaimTimeout)
        {
            // If the record has been deleted since it was read, this can be the claim of a write that is about to create it again.
            if (IsShared(row) || (await core.Backend.GetRowAsync(table, record.PartitionKey, record.RowKey, cancellationToken))?.ETag != version)
                return null;
        }

        return new UniqueClaim(index, value, partition, row.ETag, ClaimedAt(row), null);
    }

    /// <summary>Gives a claim that a failed write has joined back to the one that had it, unless somebody has written it since.</summary>
    public async Task LeaveAsync(string table, UniqueClaim claim)
    {
        if (claim.Joined is { } before)
            await core.TryExecuteAsync(table, new RowOperation(RowOperationKind.Replace, claim.Partition, LibraryKeys.ClaimRow, before.Columns, claim.ETag), CancellationToken.None);
    }

    /// <summary>Deletes a claim unless somebody has renewed or taken it since.</summary>
    public async Task ReleaseAsync(string table, UniqueClaim claim)
    {
        if (claim.IsMine)
            await core.TryExecuteAsync(table, new RowOperation(RowOperationKind.Delete, claim.Partition, LibraryKeys.ClaimRow, IfMatch: claim.ETag), CancellationToken.None);
    }

    public static (string PartitionKey, string RowKey) Owner(TableRow claim) =>
        ((string)claim.Columns[LibraryKeys.OwnerPartitionKey], (string)claim.Columns[LibraryKeys.OwnerRowKey]);

    public static DateTimeOffset ClaimedAt(TableRow claim) =>
        claim.Columns.TryGetValue(LibraryKeys.ClaimedAt, out var value) && value is DateTimeOffset time ? time : DateTimeOffset.MinValue;

    public static Dictionary<string, object> Columns(string partitionKey, string rowKey, DateTimeOffset now, string token) => new()
    {
        [LibraryKeys.OwnerPartitionKey] = partitionKey,
        [LibraryKeys.OwnerRowKey] = rowKey,
        [LibraryKeys.ClaimedAt] = now,
        [LibraryKeys.ClaimToken] = token,
    };

    /// <summary>True if the record named by a claim or index row currently has the value.</summary>
    public async Task<bool> OwnerHasValueAsync(StoreModel model, IndexModel index, TableRow claim, object value, CancellationToken cancellationToken)
    {
        var (partitionKey, rowKey) = Owner(claim);

        // U-18: a committed large unit of work may be about to give the owner the value.
        return await core.Units.ReadAsync(
                model.Table, partitionKey, () => core.Backend.GetRowAsync(model.Table, partitionKey, rowKey, cancellationToken), cancellationToken) is { } row
            && await core.Mapper.LoadAsync(model, row, index.Parts.Contains, cancellationToken) is { } owner
            && HasValue(model, index, owner, value);
    }

    public static bool HasValue(StoreModel model, IndexModel index, LoadedRecord record, object value) =>
        record.IndexedValue(model, index) is { } current && KeyPart.Encode(current) == KeyPart.Encode(value);

    private static bool IsShared(TableRow claim) => claim.Columns.ContainsKey(LibraryKeys.ClaimIsShared);

    private static string? Token(TableRow claim) => claim.Columns.TryGetValue(LibraryKeys.ClaimToken, out var token) ? token as string : null;
}

/// <summary>A claim this write has made. <paramref name="Joined"/>: the claim as it was if another write may rely on it too.</summary>
internal sealed record UniqueClaim(IndexModel Index, object Value, string Partition, ETag ETag, DateTimeOffset ClaimedAt, TableRow? Joined)
{
    /// <summary>No other running write relies on it, so it may be released.</summary>
    public bool IsMine => Joined is null;
}
