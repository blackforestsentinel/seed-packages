using Azure;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// Where the shipped in-memory account must answer like Azure although the fake of the library's own tests is stricter:
/// comparisons with a column of another type (SPEC T-3), and conditional writes. Runs on the in-memory account and on
/// Azurite, as far as Azurite answers like Azure.
/// </summary>
[Trait("Area", "Testing")]
public abstract class InMemoryFidelityTests(StorageEnvironment environment) : StorageTest(environment)
{
    /// <summary>Pairs of types on which Azurite answers equality like Azure: no match. (Azurite compares numbers and dates with text loosely, and answers 500 for a long value against an int or double column.)</summary>
    public static TheoryData<string, object, object> MismatchedForEquality => new()
    {
        { "int column, text value", 1, "1" },
        { "text column, int value", "1", 1 },
        { "long column, int value", 5L, 5 },
        { "bool column, text value", true, "true" },
        { "Guid column, text value", Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), "00112233-4455-6677-8899-aabbccddeeff" },
    };

    [StorageTheory, MemberData(nameof(MismatchedForEquality))]
    [Trait("Rule", "T-3")]
    public async Task Equality_with_a_column_of_another_type_is_no_match(string what, object stored, object value)
    {
        await Raw.ExecuteAsync(Table, [
            new RowOperation(RowOperationKind.Insert, "p", "a", new Dictionary<string, object> { ["N"] = stored }),
            new RowOperation(RowOperationKind.Insert, "p", "b", new Dictionary<string, object> { ["N"] = value }),
        ]);

        Check.Sequence(["b"], await KeysAsync(new TableFilter.Compare("N", CompareOperator.Equal, value)), $"{what}: N eq the value finds row b, which holds it, not row a, which holds the same in another type.");
    }

    [StorageFact]
    [Trait("Rule", "T-3")]
    public async Task Conditional_writes_answer_404_409_and_412_with_the_index_of_the_operation()
    {
        var etags = await Raw.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Insert, "p", "a", new Dictionary<string, object> { ["N"] = 1 })]);
        var stale = etags[0];
        await Raw.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Replace, "p", "a", new Dictionary<string, object> { ["N"] = 2 }, stale)]);

        async Task<int> FailsAsync(params RowOperation[] operations)
        {
            var e = await Check.ThrowsAsync<RowOperationException>(() => Raw.ExecuteAsync(Table, operations), "The batch fails.");
            return (e.Status * 10) + e.FailedIndex;
        }

        Check.Equal(4091, await FailsAsync(new RowOperation(RowOperationKind.Upsert, "p", "x", new Dictionary<string, object> { ["N"] = 0 }), new RowOperation(RowOperationKind.Insert, "p", "a")), "Insert of an existing row, the second operation: 409 at index 1.");
        Check.Equal(4120, await FailsAsync(new RowOperation(RowOperationKind.Replace, "p", "a", new Dictionary<string, object> { ["N"] = 3 }, stale)), "Replace with an old ETag: 412.");
        Check.Equal(4120, await FailsAsync(new RowOperation(RowOperationKind.Delete, "p", "a", IfMatch: stale)), "Delete with an old ETag: 412.");
        Check.Equal(4040, await FailsAsync(new RowOperation(RowOperationKind.Delete, "p", "missing", IfMatch: ETag.All)), "Delete of a missing row: 404.");
        Check.Sequence(["a"], (await RawRowsAsync()).Select(r => r.RowKey), "A failed batch writes nothing: row x of the first batch is not there.");
        Check.Equal(2, (await Raw.GetRowAsync(Table, "p", "a"))!.Columns["N"], "Row a is as the successful replace left it.");
    }

    protected async Task<IReadOnlyList<string>> KeysAsync(TableFilter filter) =>
        [.. (await Raw.QueryRowsAsync(Table, filter, 1000, null)).Rows.Select(r => r.RowKey)];
}

/// <summary>
/// The whole rule T-3, on the in-memory account only: Azurite is no reference here (see <see cref="InMemoryFidelityTests.MismatchedForEquality"/>).
/// </summary>
[Trait("Backend", "InMemory")]
public sealed class InMemoryFidelityTests_InMemory() : InMemoryFidelityTests(new InMemoryEnvironment())
{
    public static TheoryData<string, object, object> MismatchedTypes => new()
    {
        { "int column, text value", 1, "1" },
        { "text column, int value", "1", 1 },
        { "int column, long value", 1, 1L },
        { "long column, int value", 5L, 5 },
        { "int column, double value", 1, 1d },
        { "double column, long value", 2d, 2L },
        { "bool column, text value", true, "true" },
        { "Guid column, text value", Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), "00112233-4455-6677-8899-aabbccddeeff" },
        { "date column, text value", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "2026-01-01T00:00:00.0000000Z" },
        { "text column, date value", "2026-01-01T00:00:00.0000000Z", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) },
    };

    [StorageTheory, MemberData(nameof(MismatchedTypes))]
    [Trait("Rule", "T-3")]
    public async Task A_comparison_with_a_column_of_another_type_matches_for_no_operator(string what, object stored, object value)
    {
        await Raw.ExecuteAsync(Table, [
            new RowOperation(RowOperationKind.Insert, "p", "a", new Dictionary<string, object> { ["N"] = stored }),
            new RowOperation(RowOperationKind.Insert, "p", "b", new Dictionary<string, object> { ["N"] = value }),
        ]);

        foreach (var op in Enum.GetValues<CompareOperator>())
        {
            var keys = await KeysAsync(new TableFilter.Compare("N", op, value));
            var expected = op is CompareOperator.Equal or CompareOperator.GreaterThanOrEqual or CompareOperator.LessThanOrEqual ? new[] { "b" } : Array.Empty<string>();
            Check.Sequence(expected, keys, $"{what}: N {op} the value. Row a holds the same thing in another type and matches no operator; row b holds the value itself.");
        }
    }

    [StorageFact]
    [Trait("Rule", "T-3")]
    public async Task Rows_of_another_type_or_without_the_column_drop_out_of_and_but_not_out_of_or()
    {
        await Raw.ExecuteAsync(Table, [
            new RowOperation(RowOperationKind.Insert, "p", "a", new Dictionary<string, object> { ["N"] = 1 }),
            new RowOperation(RowOperationKind.Insert, "p", "b", new Dictionary<string, object> { ["N"] = "1" }),
            new RowOperation(RowOperationKind.Insert, "p", "c", new Dictionary<string, object> { ["M"] = 1 }),
        ]);
        TableFilter one = new TableFilter.Compare("N", CompareOperator.Equal, 1);
        TableFilter notOne = new TableFilter.Compare("N", CompareOperator.NotEqual, 1);
        TableFilter Key(string key) => new TableFilter.Compare("RowKey", CompareOperator.Equal, key);

        Check.Sequence(["a"], await KeysAsync(one), "N eq 1: the row with text in N is no match.");
        Check.Sequence([], await KeysAsync(notOne), "N ne 1: neither text in N nor a missing N is a match; ne does not mean 'not eq'.");
        Check.Sequence(["a", "c"], await KeysAsync(new TableFilter.Or([one, Key("c")])), "N eq 1 or RowKey eq 'c'.");
        Check.Sequence(["b"], await KeysAsync(new TableFilter.Or([notOne, Key("b")])), "N ne 1 or RowKey eq 'b': row b matches by its key.");
        Check.Sequence([], await KeysAsync(new TableFilter.And([Key("b"), one])), "RowKey eq 'b' and N eq 1.");
    }
}

[Trait("Backend", "Azurite")]
public sealed class InMemoryFidelityTests_Azurite() : InMemoryFidelityTests(new AzuriteEnvironment());
