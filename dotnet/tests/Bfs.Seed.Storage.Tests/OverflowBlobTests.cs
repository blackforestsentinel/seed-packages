using Azure;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC M-6: when blobs are written and deleted. Needs the log and faults of the fake.</summary>
[Trait("Area", "Mapping")]
public sealed class OverflowBlobTests() : FakeStorageTest
{
    private static readonly string Long = new('x', 40_000);

    private static Func<BackendCall, bool> BlobWrite => c => c.Kind == CallKind.WriteBlob;

    private static Func<BackendCall, bool> BlobDelete => c => c.Kind == CallKind.DeleteBlob;

    private static Func<BackendCall, bool> RowWrite => c => c.Kind == CallKind.Execute;

    [StorageFact]
    [Trait("Rule", "M-6")]
    public async Task Only_values_over_the_limit_go_to_a_blob()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();

        await store.AddAsync(new Note("f", "fits", new string('x', 32_768)));
        Check.Equal(0, Storage.BlobNames.Count, "32,768 characters fit a column, so there must be no blob.");
        await store.AddAsync(new Note("f", "long", new string('x', 32_769)));

        Check.Equal(1, Storage.BlobNames.Count, "32,769 characters do not fit, so there must be one blob.");
        Assert.StartsWith(Env.OverflowContainer + "/", Storage.BlobNames[0]);
    }

    [StorageFact]
    [Trait("Rule", "M-6")]
    public async Task The_blob_is_written_before_the_row()
    {
        var host = Host<Note>(Note.Declare);

        await host.Store<Note>().AddAsync(new Note("f", "a", Long));

        var kinds = host.Fake.Calls.Where(c => c.Kind is CallKind.WriteBlob or CallKind.Execute).Select(c => c.Kind);
        Check.Sequence([CallKind.WriteBlob, CallKind.Execute], kinds, $"Order of the writes. Calls:\n{host.Fake.Log}");
    }

    [StorageTheory]
    [InlineData("replace")]
    [InlineData("upsert")]
    [InlineData("modify")]
    [InlineData("modify of another property")]
    [InlineData("unit of work")]
    [Trait("Rule", "M-6")]
    public async Task Replacing_a_long_value_by_another_leaves_one_blob(string how)
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        var old = await store.AddAsync(new Note("f", "a", Long));
        var changed = how == "modify of another property" ? old.Value with { Count = 1 } : old.Value with { Text = Long + "new" };

        await WriteAsync(store, how, changed, old.ETag);

        Check.Equal(changed, (await store.In("f").GetAsync("a"))?.Value, $"The record after {how}.");
        Check.Equal(1, Storage.BlobNames.Count, $"Blobs after {how} of a record with one long value: the old blob must be deleted.");
    }

    [StorageTheory]
    [InlineData("upsert")]
    [InlineData("modify")]
    [InlineData("unit of work")]
    [InlineData("delete")]
    [InlineData("conditional delete")]
    [InlineData("delete in a unit of work")]
    [Trait("Rule", "M-6")]
    public async Task Shortening_or_deleting_removes_the_blob(string how)
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        var old = await store.AddAsync(new Note("f", "a", Long));

        await WriteAsync(store, how, old.Value with { Text = "short" }, old.ETag);

        Check.Equal(how.Contains("delete", StringComparison.Ordinal) ? null : "short", (await store.In("f").GetAsync("a"))?.Value.Text, $"The text after {how}.");
        Check.Sequence([], Storage.BlobNames, $"Blobs left after {how}; the record has no long value any more.");
    }

    [StorageTheory]
    [InlineData("add of an existing key")]
    [InlineData("stale replace")]
    [InlineData("replace of a missing record")]
    [InlineData("backend error")]
    [InlineData("unit of work")]
    [Trait("Rule", "M-6")]
    public async Task A_failed_write_removes_its_blob_and_keeps_the_old_one(string how)
    {
        var host = Host<Note>(Note.Declare);
        var store = host.Store<Note>();
        var old = await store.AddAsync(new Note("f", "a", Long));
        await store.In("f").ModifyAsync("a", n => n with { Count = 1 });
        var before = Storage.BlobNames;
        var value = new Note("f", "a", Long + "new");
        if (how == "backend error")
        {
            host.Fake.FailBefore(RowWrite, new RequestFailedException(503, "busy"));
        }

        await Check.ThrowsAsync<Exception>(
            () => how switch
            {
                "add of an existing key" => store.AddAsync(value),
                "stale replace" => store.ReplaceAsync(value, old.ETag),
                "replace of a missing record" => store.ReplaceAsync(value with { Id = "missing" }, old.ETag),
                "backend error" => store.UpsertAsync(value),
                _ => store.In("f").BeginUnitOfWork().Add(value with { Id = "b" }).Add(value).CommitAsync(),
            },
            $"{how} must fail.");

        Check.Sequence(before, Storage.BlobNames, $"After a failed write ({how}) only the blobs from before must exist. Calls:\n{host.Fake.Log}");
        Check.Equal(Long, (await store.In("f").GetAsync("a"))?.Value.Text, "The record must be unchanged and readable.");
    }

    [StorageFact]
    [Trait("Rule", "M-6")]
    public async Task A_failed_blob_write_fails_the_operation_and_writes_no_row()
    {
        var host = Host<Note>(Note.Declare);
        var error = new RequestFailedException(503, "busy");
        host.Fake.FailBefore(BlobWrite, error);

        var exception = await Check.ThrowsAsync<RequestFailedException>(() => host.Store<Note>().AddAsync(new Note("f", "a", Long)), "The blob could not be written.");

        Assert.Same(error, exception);
        Check.Equal(0, Storage.Rows(Table).Count, "Without the blob the row must not be written.");
    }

    [StorageTheory]
    [InlineData("replace")]
    [InlineData("upsert")]
    [InlineData("modify")]
    [InlineData("unit of work")]
    [InlineData("delete")]
    [InlineData("delete in a unit of work")]
    [Trait("Rule", "M-6")]
    public async Task Failing_to_delete_the_old_blob_does_not_fail_the_write(string how)
    {
        var host = Host<Note>(Note.Declare);
        var store = host.Store<Note>();
        var old = await store.AddAsync(new Note("f", "a", Long));
        host.Fake.FailBefore(BlobDelete, new RequestFailedException(503, "busy"), times: int.MaxValue);

        var exception = await Check.Capture(() => WriteAsync(store, how, old.Value with { Text = Long + "new" }, old.ETag));

        Check.Null(exception, $"A blob that cannot be deleted must not fail the {how}.");
        Check.Equal(how.Contains("delete", StringComparison.Ordinal) ? null : Long + "new", (await store.In("f").GetAsync("a"))?.Value.Text, $"The text after {how}.");
    }

    [StorageFact]
    [Trait("Rule", "M-6")]
    public async Task Failing_to_delete_the_new_blob_does_not_hide_the_conflict()
    {
        var host = Host<Note>(Note.Declare);
        await host.Store<Note>().AddAsync(new Note("f", "a", "short"));
        host.Fake.FailBefore(BlobDelete, new RequestFailedException(503, "busy"), times: int.MaxValue);

        await Check.ThrowsAsync<DuplicateKeyException>(() => host.Store<Note>().AddAsync(new Note("f", "a", Long)), "The key exists; the failed clean-up must not replace this exception.");
    }

    [StorageFact]
    [Trait("Rule", "M-6")]
    public async Task Cancelling_the_row_write_removes_the_new_blob()
    {
        var host = Host<Note>(Note.Declare);
        using var cancellation = new CancellationTokenSource();
        host.Fake.RunBefore(RowWrite, () => cancellation.CancelAsync());

        await Check.ThrowsAsync<OperationCanceledException>(() => host.Store<Note>().AddAsync(new Note("f", "a", Long), cancellation.Token), "The token was cancelled before the row was written.");

        Check.Sequence([], Storage.BlobNames, $"Blobs left. The row was not written, so the blob of the cancelled write must be deleted, although the token is cancelled: neither the look at the row (B-8) nor the clean-up may use the cancelled token. Calls:\n{host.Fake.Log}");
    }

    [StorageTheory]
    [InlineData("add", false)]
    [InlineData("add", true)]
    [InlineData("replace", false)]
    [InlineData("replace", true)]
    [InlineData("upsert", false)]
    [InlineData("upsert", true)]
    [InlineData("modify", false)]
    [InlineData("modify", true)]
    [InlineData("unit of work", false)]
    [InlineData("unit of work", true)]
    [Trait("Rule", "B-8")]
    [Trait("Rule", "M-6")]
    public async Task A_write_whose_answer_is_lost_keeps_its_blob(string how, bool readsFailToo)
    {
        var (host, other) = (Host<Note>(Note.Declare), Host<Note>(Note.Declare));
        var old = how == "add" ? null : await other.Store<Note>().AddAsync(new Note("f", "a", Long + "old"));
        var (error, blind) = (new RequestFailedException(500, "answer lost"), new RequestFailedException(503, "cannot read"));
        var written = false;
        host.Fake.RunAfter(RowWrite, () => Task.FromResult(written = true));
        host.Fake.FailAfter(RowWrite, error);
        if (readsFailToo)
        {
            host.Fake.FailBefore(c => written && c.IsRead, blind, times: int.MaxValue);
        }

        var value = new Note("f", "a", Long + "new");
        var situation = $"{how} of a record with a long text: the write of the row took effect, but threw{(readsFailToo ? ", and every read after it fails, so the library cannot find out" : "")}";
        var exception = await Check.ThrowsAsync<RequestFailedException>(
            () => how == "add" ? host.Store<Note>().AddAsync(value) : WriteAsync(host.Store<Note>(), how, value, old!.ETag), $"{situation}.");

        Assert.True(ReferenceEquals(error, exception), $"{situation}. The exception of the write must pass through (B-8), but was: {exception}\nCalls:\n{host.Fake.Log}");
        Stored<Note>? read = null;
        var failure = await Check.Capture(async () => read = await other.Store<Note>().In("f").GetAsync("a"));
        Assert.True(failure is null, $"{situation}. The row is written and names the new blob, so the blob must not be deleted, but the record cannot be read any more: {failure}\nCalls:\n{host.Fake.Log}");
        Check.Equal(value, read?.Value, $"{situation}. The record as another instance reads it. Calls:\n{host.Fake.Log}");
    }

    [StorageTheory]
    [InlineData("add")]
    [InlineData("replace")]
    [InlineData("unit of work")]
    [Trait("Rule", "B-8")]
    [Trait("Rule", "M-6")]
    public async Task A_cancellation_that_comes_after_the_row_was_written_keeps_the_blob(string how)
    {
        var (host, other) = (Host<Note>(Note.Declare), Host<Note>(Note.Declare));
        var old = how == "add" ? null : await other.Store<Note>().AddAsync(new Note("f", "a", Long + "old"));
        using var cancellation = new CancellationTokenSource();
        host.Fake.RunAfter(RowWrite, () => cancellation.CancelAsync());
        host.Fake.FailAfter(RowWrite, new OperationCanceledException(cancellation.Token));
        var (store, value) = (host.Store<Note>(), new Note("f", "a", Long + "new"));

        var situation = $"{how} of a record with a long text: the token was cancelled while the row was written, so the write took effect, but threw an OperationCanceledException";
        await Check.ThrowsAsync<OperationCanceledException>(() => how switch
        {
            "add" => store.AddAsync(value, cancellation.Token),
            "replace" => store.ReplaceAsync(value, old!.ETag, cancellation.Token),
            _ => store.In("f").BeginUnitOfWork().Upsert(value).CommitAsync(cancellation.Token),
        }, $"{situation}.");

        Stored<Note>? read = null;
        var failure = await Check.Capture(async () => read = await other.Store<Note>().In("f").GetAsync("a"));
        Assert.True(failure is null, $"{situation}. A cancellation does not say that nothing was written (B-8): the row is there and names the new blob, so the blob must not be deleted, but the record cannot be read any more: {failure}\nCalls:\n{host.Fake.Log}");
        Check.Equal(value, read?.Value, $"{situation}. The record as another instance reads it. Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "B-8")]
    [Trait("Rule", "M-6")]
    public async Task A_write_that_failed_while_nothing_can_be_read_loses_no_text()
    {
        var (host, other) = (Host<Note>(Note.Declare), Host<Note>(Note.Declare));
        var old = await other.Store<Note>().AddAsync(new Note("f", "a", Long + "old"));
        var failed = false;
        host.Fake.RunBefore(RowWrite, () => Task.FromResult(failed = true));
        host.Fake.FailBefore(RowWrite, new RequestFailedException(500, "not written"));
        host.Fake.FailBefore(c => failed && c.IsRead, new RequestFailedException(503, "cannot read"), times: int.MaxValue);

        await Check.ThrowsAsync<RequestFailedException>(() => host.Store<Note>().ReplaceAsync(new Note("f", "a", Long + "new"), old.ETag), "The write of the row fails, and every read after it too.");

        Check.Equal(old, await other.Store<Note>().In("f").GetAsync("a"), $"The record is unchanged and its old blob still there. Calls:\n{host.Fake.Log}");
        var replaced = await other.Store<Note>().ReplaceAsync(new Note("f", "a", "short"), old.ETag);
        Check.Equal("short", (await other.Store<Note>().In("f").GetAsync("a"))?.Value.Text, "The write can be repeated with the same ETag.");
        Assert.True(replaced.ETag != old.ETag, "The repeated write returns a new ETag.");
    }

    [StorageTheory]
    [InlineData("GetAsync", "replaced by another long text")]
    [InlineData("GetAsync", "replaced by a short text")]
    [InlineData("GetAsync", "deleted")]
    [InlineData("a query", "replaced by another long text")]
    [InlineData("a query", "replaced by a short text")]
    [InlineData("a query", "deleted")]
    [Trait("Rule", "M-6")]
    public async Task A_read_is_not_hurt_by_a_write_that_removes_the_blob_under_it(string read, string change)
    {
        var (host, other) = (Host<Note>(Note.Declare), Host<Note>(Note.Declare));
        var theirs = other.Store<Note>();
        await theirs.AddAsync(new Note("f", "a", Long + "old"));
        var untouched = await theirs.AddAsync(new Note("f", "b", Long + "b"));
        Stored<Note>? now = null;

        // The reader has the row. Before it gets the text, another instance writes the record, which deletes the blob of the old text.
        host.Fake.RunAfter(c => c.IsRead && c.RowsReturned > 0, async () =>
        {
            if (change == "deleted")
            {
                await theirs.In("f").DeleteAsync("a");
            }
            else
            {
                now = await theirs.UpsertAsync(new Note("f", "a", change == "replaced by a short text" ? "short" : Long + "new"));
            }
        });

        IReadOnlyList<Stored<Note>> result = [];
        var exception = await Check.Capture(async () => result = read == "GetAsync"
            ? await host.Store<Note>().In("f").GetAsync("a") is { } found ? [found] : []
            : await host.Store<Note>().In("f").Query().ToListAsync());

        var what = $"{read} had read the row of a record with a text of 40,003 characters, when another instance wrote the record ({change}) and so deleted the blob of that text. Calls of the reader:\n{host.Fake.Log}\n";
        Assert.True(exception is null, $"{what}The caller must notice nothing of blobs (M-6), but: {exception}");
        Stored<Note>[] expected = read == "GetAsync" ? [.. now is null ? Array.Empty<Stored<Note>>() : [now]] : [.. now is null ? Array.Empty<Stored<Note>>() : [now], untouched];
        Check.Sequence(expected.Select(Show), result.Select(Show), $"{what}Result: the old text is gone with its blob, so only the record as it is now can be returned, complete.");

        static string Show(Stored<Note> note) => $"{note.Value.Id}: {note.Value.Text?.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"} characters ending in '{note.Value.Text?[^Math.Min(note.Value.Text.Length, 5)..]}', ETag {note.ETag}";
    }

    private static async Task WriteAsync(IStore<Note> store, string how, Note value, ETag etag)
    {
        var partition = store.In(value.Folder);
        await (how switch
        {
            "replace" => store.ReplaceAsync(value, etag),
            "upsert" => store.UpsertAsync(value),
            "modify" or "modify of another property" => partition.ModifyAsync(value.Id, _ => value),
            "unit of work" => partition.BeginUnitOfWork().Upsert(value).CommitAsync(),
            "delete" => partition.DeleteAsync(value.Id),
            "conditional delete" => partition.DeleteAsync(value.Id, etag),
            "delete in a unit of work" => partition.BeginUnitOfWork().Delete<Note>(value.Id).CommitAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(how), how, null),
        });
    }
}
