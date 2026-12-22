namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// Moves files between records (F-8 to F-13). Before a record is committed, its new files and those it drops are claimed
/// for it; afterwards they become attached or are deleted. A crash in between leaves claims, and the cleanup then decides
/// by the record. A claim changes the ETag of the row, so nobody settles a file that another write has claimed since.
/// </summary>
internal sealed class FileTracker(StorageCore core)
{
    private const int Attempts = 5;

    private TimeSpan GracePeriod => core.Options.FileGracePeriod;

    /// <summary>Claims a file that the record does not have yet.</summary>
    public async Task ClaimNewAsync(FileId file, FileOwner owner, string token, List<FileClaim> held, CancellationToken cancellationToken)
    {
        // F-20: a reference to a container that is not declared is refused before anything is claimed.
        core.FilePlaces.Resolve(file.Container, "value");
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var row = await core.FileRows.GetAsync(file, cancellationToken);
            if (row is null || row.State is FileState.Deleting or FileState.Deleted || row.Ticket is { UploadedAt: null })
                throw NotFound(file.Name);
            if (row.Owner is { } current && current != owner && await BelongsToOwnerAsync(row, cancellationToken))
                throw new FileInUseException(file.Name);
            if (await core.FileBackend.GetSizeAsync(core.FilePlaces.ContainerOf(file.Container), file.Name, cancellationToken) is null)
                throw NotFound(file.Name);
            if (await TryClaimAsync(row, owner, token, isNew: true, held, cancellationToken))
                return;
        }

        throw new FileInUseException(file.Name);
    }

    /// <summary>Claims a file that the record is about to drop.</summary>
    public async Task ClaimDroppedAsync(FileId file, FileOwner owner, string token, List<FileClaim> held, CancellationToken cancellationToken)
    {
        // F-34: the container is raw by now. The record drops its reference, and the blob stays.
        if (core.FilePlaces.IsRaw(file.Container))
            return;
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var row = await core.FileRows.GetAsync(file, cancellationToken)
                // The record has a file nobody tracked. From now on it is.
                ?? new FileRow { Name = file.Name, Container = file.Container, State = FileState.Attached, Owner = owner };
            if (row.State is FileState.Deleting or FileState.Deleted)
                return;
            if (row.Owner is { } current && current != owner && await BelongsToOwnerAsync(row, cancellationToken))
                return;
            if (await TryClaimAsync(row, owner, token, isNew: false, held, cancellationToken))
                return;
        }

        throw new FileInUseException(file.Name);
    }

    /// <summary>Renews a claim shortly before the record is committed, so that the cleanup does not take the file for abandoned.</summary>
    public async Task RenewAsync(FileClaim claim, FileOwner owner, string token, List<FileClaim> held, CancellationToken cancellationToken)
    {
        if (await TryClaimAsync(claim.Row, owner, token, claim.IsNew, held, cancellationToken, claim.IsMine))
            return;
        if (claim.IsNew)
            await ClaimNewAsync(claim.Row.Id, owner, token, held, cancellationToken);
        else
            await ClaimDroppedAsync(claim.Row.Id, owner, token, held, cancellationToken);
    }

    public bool NeedsRenewal(FileClaim claim) => core.Now - claim.Row.ClaimedAt >= GracePeriod / 2;

    /// <summary>
    /// Finishes a claim after the write. A file that another running write of the record had claimed before stays claimed even if
    /// this write took effect: the other one may still put the file into the record, also after it has been deleted. The
    /// cleanup settles it once the grace period is over.
    /// </summary>
    public async Task SettleAsync(FileClaim claim, bool recordHasFile)
    {
        if (!claim.IsMine)
            return;
        if (recordHasFile)
            await core.FileRows.TryWriteAsync(Attached(claim.Row), CancellationToken.None);
        else if (claim.IsNew)
            await core.FileRows.TryWriteAsync(claim.Row with { State = FileState.Free, Owner = null, ClaimedAt = null, Token = null }, CancellationToken.None);
        else if (await DropAsync(claim.Row, CancellationToken.None) is null
            && await core.FileRows.GetAsync(claim.Row.Id, CancellationToken.None) is { State: FileState.Attached } kept
            && kept.Owner == claim.Row.Owner
            && await OwnerHasAsync(kept, CancellationToken.None) == false)
            // The commit took so long that the cleanup has seen the file in the record and settled the claim.
            await DropAsync(kept, CancellationToken.None);
    }

    /// <summary>
    /// Deletes a file unless its row has changed since it was read. The row goes last, so that a crash leaves nothing
    /// untracked, and stays while the upload URL could create the blob again.
    /// </summary>
    /// <returns>True if there was a blob; null if the row has changed.</returns>
    public async Task<bool?> DeleteAsync(FileRow row, DateTimeOffset since, CancellationToken cancellationToken)
    {
        // F-34: never a blob of a raw container; only the tracking ends.
        if (core.FilePlaces.IsRaw(row.Container))
            return await ReleaseAsync(row, cancellationToken);

        var deleting = await core.FileRows.TryWriteAsync(
            (row with { State = FileState.Deleting, Owner = null, ClaimedAt = null, Token = null }).WithSince(since), cancellationToken);
        if (deleting is null)
            return null;

        var existed = await core.FileBackend.DeleteAsync(core.FilePlaces.ContainerOf(row.Container), row.Name, cancellationToken);
        if (row.Ticket is { } ticket && ticket.ExpiresAt + GracePeriod > core.Now)
            await core.FileRows.TryWriteAsync(deleting with { State = FileState.Deleted }, cancellationToken);
        else
            await core.FileRows.TryDeleteAsync(deleting, cancellationToken);
        return existed;
    }

    /// <summary>
    /// F-24: ends the tracking of an adopted blob and leaves the blob, unless the row has changed since it was read.
    /// </summary>
    /// <returns>False (no blob was deleted); null if the row has changed.</returns>
    public async Task<bool?> ReleaseAsync(FileRow row, CancellationToken cancellationToken) =>
        await core.FileRows.TryDeleteAsync(row, cancellationToken) ? false : null;

    /// <summary>What becomes of a file its record has dropped: deleted, or for an adopted blob that is to stay, released (F-24).</summary>
    public Task<bool?> DropAsync(FileRow row, CancellationToken cancellationToken) =>
        row.Adoption is { } adoption && !(adoption.Owned && adoption.DeleteWithRecord) ? ReleaseAsync(row, cancellationToken) : DeleteAsync(row, core.Now, cancellationToken);

    /// <summary>
    /// True if the file counts as one of its owner: it has it, or a write has claimed it for the owner within the grace period.
    /// </summary>
    public async Task<bool> BelongsToOwnerAsync(FileRow row, CancellationToken cancellationToken) =>
        row.State == FileState.Claimed && core.Now - row.ClaimedAt < GracePeriod || await OwnerHasAsync(row, cancellationToken) != false;

    /// <summary>Whether the record named by the row has the file; null if its type is not registered here.</summary>
    public async Task<bool?> OwnerHasAsync(FileRow row, CancellationToken cancellationToken)
    {
        if (row.Owner is not { } owner)
            return false;
        if (core.Registry.Find(owner.Table, owner.Kind, owner.PartitionKey) is not { } model)
            return null;

        // U-18: a committed large unit of work may be about to give the owner the file.
        return await core.Units.ReadAsync(
                model.Table, owner.PartitionKey,
                () => core.Backend.GetRowAsync(model.Table, owner.PartitionKey, owner.RowKey, cancellationToken), cancellationToken) is { } record
            && await core.Mapper.LoadAsync(model, record, p => p.Files is not null, cancellationToken) is { } loaded
            && FilesOf(model, loaded.Values).Contains(row.Id);
    }

    /// <summary>The files of a record, each once; references to the default container by name count as the same file (F-20).</summary>
    public IReadOnlySet<FileId> FilesOf(StoreModel model, object?[] values) =>
        model.FileProperties.SelectMany(p => p.Files!.References(model.ValueOf(values, p))).Select(core.FilePlaces.Unchecked).ToHashSet();

    /// <summary>The row of a file its record has; an adopted blob is the record's from now on (F-24).</summary>
    public static FileRow Attached(FileRow row) => row with
    {
        State = FileState.Attached,
        Since = null,
        ClaimedAt = null,
        Token = null,
        Adoption = row.Adoption is { } adoption ? adoption with { Owned = true } : null,
    };

    public static FileNotFoundException NotFound(string name) => new($"File {name} does not exist.", name);

    private async Task<bool> TryClaimAsync(
        FileRow row, FileOwner owner, string token, bool isNew, List<FileClaim> held, CancellationToken cancellationToken, bool? isMine = null)
    {
        var mine = isMine ?? (row.State != FileState.Claimed || core.Now - row.ClaimedAt >= GracePeriod);
        // A record drops only files it has had: an adopted blob is its own from then on (F-24).
        var adoption = !isNew && row.Adoption is { } adopted ? adopted with { Owned = true } : row.Adoption;
        var claimed = (row with { State = FileState.Claimed, Owner = owner, ClaimedAt = core.Now, Token = token, Adoption = adoption }).WithSince(core.Now);
        try
        {
            if (await core.FileRows.TryWriteAsync(claimed, cancellationToken) is not { } written)
                return false;
            Hold(written);
            return true;
        }
        catch
        {
            if (await Quietly.GetAsync(() => core.FileRows.GetAsync(row.Id, CancellationToken.None)) is { } found && found.Token == token)
                Hold(found);
            throw;
        }

        void Hold(FileRow written)
        {
            held.RemoveAll(c => c.Row.Id == row.Id);
            held.Add(new FileClaim(written, isNew, mine));
        }
    }
}

/// <summary>A file claimed by this write. <paramref name="IsMine"/>: no other running write of the record relies on the claim.</summary>
internal sealed record FileClaim(FileRow Row, bool IsNew, bool IsMine);
