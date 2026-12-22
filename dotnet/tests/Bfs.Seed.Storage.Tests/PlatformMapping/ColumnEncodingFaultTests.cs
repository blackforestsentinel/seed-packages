namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC M-13 with B-7, B-8, I-11 and W-3: encoded properties when a write fails, is cancelled or races another instance.</summary>
[Trait("Area", "Mapping")]
public sealed class ColumnEncodingFaultTests() : FakeStorageTest
{
    private static void DeclareUnique(StoreBuilder<Contract> store) =>
        Contract.Declare(store.Column(x => x.Note, new FragileCodec("bad")).UniqueIndex(x => x.Email, IndexScope.Global));

    [StorageFact]
    [Trait("Rule", "M-13")]
    [Trait("Rule", "I-11")]
    public async Task A_codec_that_throws_leaves_no_claim_no_blob_and_no_row()
    {
        var store = Host<Contract>(DeclareUnique).Store<Contract>();

        await Check.ThrowsAsync<ArgumentException>(
            () => store.AddAsync(new Contract("t", "a") { Email = "a@example.com", Label = new Tag(new string('x', 40_000)), Note = "bad" }),
            "Encode throws.");

        Check.Sequence([], Storage.Rows(Table).Select(r => $"{r.PartitionKey}/{r.RowKey}"), "No record, index or claim row.");
        Check.Sequence([], Storage.BlobNames, "No overflow blob.");
        await store.AddAsync(new Contract("u", "b") { Email = "a@example.com" });
        Check.Equal("b", Check.NotNull(await store.FindByUniqueAsync("Email", "a@example.com"), "The value is free at once.").Value.Id, "Taken by another record.");
    }

    [StorageFact]
    [Trait("Rule", "B-8")]
    public async Task After_a_lost_answer_the_encoded_record_and_its_blob_stay()
    {
        var host = Host<Contract>(Contract.Declare);
        var store = host.Store<Contract>();
        var value = new Contract("t", "a") { Role = Role.Owner, Price = 7.25m, Budget = new Money(9), Label = new Tag(new string('y', 40_000)) };
        host.Fake.FailAfter(c => c.IsRecordWrite && c.Target == Table, new TimeoutException("answer lost"));

        await Check.ThrowsAsync<TimeoutException>(() => store.AddAsync(value), "The exception passes through (B-6).");

        Check.Equal(value, Check.NotNull(await store.In("t").GetAsync("a"), "The write took effect.").Value, "All values, the long label from its blob.");
        Check.Equal(1, Storage.BlobNames.Count, "The blob of the record that exists is kept.");
    }

    [StorageFact]
    [Trait("Rule", "B-8")]
    public async Task After_a_failed_write_of_an_encoded_record_its_blob_is_removed()
    {
        var host = Host<Contract>(Contract.Declare);
        host.Fake.FailBefore(c => c.IsRecordWrite && c.Target == Table, new TimeoutException("no answer"));

        await Check.ThrowsAsync<TimeoutException>(() => host.Store<Contract>().AddAsync(new Contract("t", "a") { Label = new Tag(new string('y', 40_000)) }), "Failed write.");

        Check.Null(await Raw.GetRowAsync(Table, "t", "a"), "Nothing written.");
        Check.Sequence([], Storage.BlobNames, "The new blob is deleted after the write did not take effect.");
    }

    [StorageFact]
    [Trait("Rule", "B-7")]
    public async Task A_cancelled_write_of_an_encoded_record_writes_nothing()
    {
        var store = Host<Contract>(Contract.Declare).Store<Contract>();

        await Check.ThrowsAsync<OperationCanceledException>(() => store.AddAsync(new Contract("t", "a") { Role = Role.Admin }, new CancellationToken(true)), "Cancelled.");

        Check.Null(await Raw.GetRowAsync(Table, "t", "a"), "Nothing written.");
    }

    [StorageFact]
    [Trait("Rule", "W-3")]
    [Trait("Rule", "M-15")]
    public async Task Two_instances_with_different_encodings_racing_on_one_record_lose_no_change()
    {
        var old = Host<Invitation>(Invitation.DeclarePlain);
        var current = Host<Invitation>(Invitation.DeclareEncoded);
        await current.Store<Invitation>().AddAsync(new Invitation("t", "a", Role.Viewer, 1m));
        var interleaved = false;
        current.Fake.RunBefore(c => c.IsRecordWrite && c.Target == Table && !interleaved, async () =>
        {
            interleaved = true;
            await old.Store<Invitation>().In("t").ModifyAsync("a", i => i with { State = Status.Archived });
        });

        var result = await current.Store<Invitation>().In("t").ModifyAsync("a", i => i with { Role = Role.Owner, Fee = i.Fee + 1 });

        Check.Equal(new Invitation("t", "a", Role.Owner, 2m) { State = Status.Archived }, Check.NotNull(result, "Modified.").Value, "The retry sees the change of the other instance.");
        var row = Check.NotNull(await Raw.GetRowAsync(Table, "t", "a"), "Row.").Columns;
        Check.Equal(((object)4, (object)3, (object)2.0), (row["Role"], row["State"], row["Fee"]), "Written last in the declared encoding of the instance that won.");
    }
}
