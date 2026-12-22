namespace Bfs.Seed.Storage.Tests.EdgeCases;

/// <summary>SPEC B-3 and U-3: batches that small values and long keys fill up.</summary>
[Trait("Area", "UnitsOfWork")]
[Trait("Category", "EdgeCase")]
public sealed class BatchLimitEdgeCaseTests() : FakeStorageTest
{
    [StorageFact]
    [Trait("Rule", "B-3")]
    [Trait("Rule", "U-3")]
    public async Task A_batch_of_many_small_values_and_long_keys_is_made_to_fit()
    {
        // Partition and keys of 1,024 '@' are stored verbatim (K-3) and count 6 bytes per character in a batch (B-3), and so do
        // the key columns (M-8). 90 texts of 33 umlauts count 198 bytes each. One record: about 42,900 bytes; 100 records:
        // about 4.29 MB, over 4 MiB. Each record is far below 1 MiB, so U-3 applies: values overflow until the batch fits,
        // which is possible, since a value moved to a blob leaves only its name behind.
        var partition = new string('@', 1024);
        var store = Host<Form>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Form>();
        var forms = Enumerable.Range(0, 100).Select(i => new Form(partition, new string('@', 1021) + $"{i:D3}")).ToArray();
        var unit = store.In(partition).BeginUnitOfWork();
        foreach (var form in forms)
        {
            unit.Add(form);
        }

        var exception = await Check.Capture(() => unit.CommitAsync());

        Assert.True(exception is null, $"A unit of work of 100 records with keys of 1,024 characters and 90 texts of 33 umlauts each, about 4.29 MB by the count of B-3 for a batch; U-3: values must overflow until it fits. It threw: {exception}");
        Check.Sequence(forms, (await store.In(partition).Query().ToListAsync()).Select(x => x.Value), "All 100 records with their texts.");
    }

    /// <summary>90 short texts, each below the size at which moving it to a blob would pay off on its own.</summary>
    public sealed record Form(string Group, string Id)
    {
        private static readonly string Filler = new('ü', 33);

        public string P00 { get; init; } = Filler;

        public string P01 { get; init; } = Filler;

        public string P02 { get; init; } = Filler;

        public string P03 { get; init; } = Filler;

        public string P04 { get; init; } = Filler;

        public string P05 { get; init; } = Filler;

        public string P06 { get; init; } = Filler;

        public string P07 { get; init; } = Filler;

        public string P08 { get; init; } = Filler;

        public string P09 { get; init; } = Filler;

        public string P10 { get; init; } = Filler;

        public string P11 { get; init; } = Filler;

        public string P12 { get; init; } = Filler;

        public string P13 { get; init; } = Filler;

        public string P14 { get; init; } = Filler;

        public string P15 { get; init; } = Filler;

        public string P16 { get; init; } = Filler;

        public string P17 { get; init; } = Filler;

        public string P18 { get; init; } = Filler;

        public string P19 { get; init; } = Filler;

        public string P20 { get; init; } = Filler;

        public string P21 { get; init; } = Filler;

        public string P22 { get; init; } = Filler;

        public string P23 { get; init; } = Filler;

        public string P24 { get; init; } = Filler;

        public string P25 { get; init; } = Filler;

        public string P26 { get; init; } = Filler;

        public string P27 { get; init; } = Filler;

        public string P28 { get; init; } = Filler;

        public string P29 { get; init; } = Filler;

        public string P30 { get; init; } = Filler;

        public string P31 { get; init; } = Filler;

        public string P32 { get; init; } = Filler;

        public string P33 { get; init; } = Filler;

        public string P34 { get; init; } = Filler;

        public string P35 { get; init; } = Filler;

        public string P36 { get; init; } = Filler;

        public string P37 { get; init; } = Filler;

        public string P38 { get; init; } = Filler;

        public string P39 { get; init; } = Filler;

        public string P40 { get; init; } = Filler;

        public string P41 { get; init; } = Filler;

        public string P42 { get; init; } = Filler;

        public string P43 { get; init; } = Filler;

        public string P44 { get; init; } = Filler;

        public string P45 { get; init; } = Filler;

        public string P46 { get; init; } = Filler;

        public string P47 { get; init; } = Filler;

        public string P48 { get; init; } = Filler;

        public string P49 { get; init; } = Filler;

        public string P50 { get; init; } = Filler;

        public string P51 { get; init; } = Filler;

        public string P52 { get; init; } = Filler;

        public string P53 { get; init; } = Filler;

        public string P54 { get; init; } = Filler;

        public string P55 { get; init; } = Filler;

        public string P56 { get; init; } = Filler;

        public string P57 { get; init; } = Filler;

        public string P58 { get; init; } = Filler;

        public string P59 { get; init; } = Filler;

        public string P60 { get; init; } = Filler;

        public string P61 { get; init; } = Filler;

        public string P62 { get; init; } = Filler;

        public string P63 { get; init; } = Filler;

        public string P64 { get; init; } = Filler;

        public string P65 { get; init; } = Filler;

        public string P66 { get; init; } = Filler;

        public string P67 { get; init; } = Filler;

        public string P68 { get; init; } = Filler;

        public string P69 { get; init; } = Filler;

        public string P70 { get; init; } = Filler;

        public string P71 { get; init; } = Filler;

        public string P72 { get; init; } = Filler;

        public string P73 { get; init; } = Filler;

        public string P74 { get; init; } = Filler;

        public string P75 { get; init; } = Filler;

        public string P76 { get; init; } = Filler;

        public string P77 { get; init; } = Filler;

        public string P78 { get; init; } = Filler;

        public string P79 { get; init; } = Filler;

        public string P80 { get; init; } = Filler;

        public string P81 { get; init; } = Filler;

        public string P82 { get; init; } = Filler;

        public string P83 { get; init; } = Filler;

        public string P84 { get; init; } = Filler;

        public string P85 { get; init; } = Filler;

        public string P86 { get; init; } = Filler;

        public string P87 { get; init; } = Filler;

        public string P88 { get; init; } = Filler;

        public string P89 { get; init; } = Filler;
    }
}
