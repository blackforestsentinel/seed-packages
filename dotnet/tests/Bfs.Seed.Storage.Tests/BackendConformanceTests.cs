using System.Text;
using Azure;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// What <see cref="IStorageBackend"/> promises. Runs against the fake and against
/// <see cref="AzureStorageBackend"/> on Azurite: it proves that both behave alike, so that the other tests may
/// trust the fake.
/// </summary>
[Trait("Area", "Backend")]
public abstract class BackendConformanceTests(StorageEnvironment environment) : StorageTest(environment)
{
    public static TheoryData<string> ColumnTypes => [.. Values.Keys];

    private static readonly Dictionary<string, object[]> Values = new()
    {
        ["string"] = ["a", "", " ", "O'Brien & \"Söhne\" <😀>\r\n\t", "ZZ", "ÿ", "true", "2026-01-01T00:00:00Z"],
        ["bool"] = [false, true],
        ["int"] = [int.MinValue, -1, 0, int.MaxValue],
        ["long"] = [long.MinValue, -1L, 0L, 5_000_000_000L, long.MaxValue],
        ["double"] = [-1.5e300, -0.1, 0d, 1d, 1e-300, double.MaxValue],
        ["Guid"] = [Guid.Empty, Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100")],
        ["DateTimeOffset"] = [new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(1234567), DateTimeOffset.MaxValue],
        ["bytes"] = [Array.Empty<byte>(), new byte[] { 0, 255, 128 }],
    };

    [StorageFact]
    [Trait("Rule", "B-1")]
    public async Task GetRow_returns_null_for_a_missing_row() =>
        Check.Null(await Raw.GetRowAsync(Table, "p", "missing"), "GetRowAsync must return null for a row that does not exist.");

    [StorageTheory, MemberData(nameof(ColumnTypes))]
    [Trait("Rule", "B-1")]
    public async Task Column_values_come_back_with_type_and_value(string type)
    {
        var columns = Values[type].Select((v, i) => (Name: $"C{i}", Value: v)).ToArray();
        await WriteRawAsync("p", "r", columns);

        var row = Check.NotNull(await Raw.GetRowAsync(Table, "p", "r"), "The row was written.");

        Check.Sequence(["C0", .. columns.Skip(1).Select(c => c.Name)], row.Columns.Keys.Order(StringComparer.Ordinal), "A row has exactly the columns written; PartitionKey, RowKey, Timestamp and ETag are no columns.");
        foreach (var (name, value) in columns)
        {
            Check.Equal(value.GetType(), row.Columns[name].GetType(), $"Type of a {type} column.");
            if (value is byte[] bytes)
            {
                Check.Sequence(bytes, (byte[])row.Columns[name], "Content of a byte[] column.");
            }
            else
            {
                Check.Equal(value, row.Columns[name], $"Value of a {type} column.");
            }
        }
    }

    [StorageFact]
    [Trait("Rule", "B-1")]
    public async Task Dates_come_back_in_UTC()
    {
        var local = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.FromHours(2));
        await WriteRawAsync("p", "r", ("When", local));

        var value = (DateTimeOffset)(await Raw.GetRowAsync(Table, "p", "r"))!.Columns["When"];

        Check.Equal(TimeSpan.Zero, value.Offset, "Dates are returned in UTC.");
        Check.Equal(local.UtcDateTime, value.UtcDateTime, "The instant must not change.");
    }

    [StorageFact]
    [Trait("Rule", "B-3")]
    public async Task Values_and_keys_at_the_limits_are_accepted()
    {
        // Azurite allows keys of 512 characters only, the service 1,024.
        var key = new string('k', Env is FakeEnvironment ? 1024 : 512);
        await WriteRawAsync(key, key, ("Text", new string('ä', 32_768)), ("Bytes", new byte[65_536]));

        var row = Check.NotNull(await Raw.GetRowAsync(Table, key, key), "The row was written.");

        Check.Equal(32_768, ((string)row.Columns["Text"]).Length, "Characters of the text.");
        Check.Equal(65_536, ((byte[])row.Columns["Bytes"]).Length, "Bytes of the array.");
    }

    [StorageFact]
    [Trait("Rule", "B-1")]
    public async Task Every_write_changes_the_ETag_and_returns_it()
    {
        var inserted = (await Raw.ExecuteAsync(Table, [Insert("r", 1)]))[0];
        var read = (await Raw.GetRowAsync(Table, "p", "r"))!.ETag;
        var replaced = (await Raw.ExecuteAsync(Table, [Replace("r", 1, read)]))[0];
        var upserted = (await Raw.ExecuteAsync(Table, [Upsert("r", 1)]))[0];
        var last = (await Raw.GetRowAsync(Table, "p", "r"))!.ETag;

        Check.Equal(inserted, read, "The ETag of the insert must be the one a read returns.");
        Check.Equal(upserted, last, "The ETag of the upsert must be the one a read returns.");
        Check.Equal(3, new[] { inserted, replaced, upserted }.Distinct().Count(), "Each write gives a new ETag, even with the same content.");
    }

    [StorageFact]
    [Trait("Rule", "B-1")]
    public async Task Batch_returns_one_ETag_per_operation_and_default_for_deletes()
    {
        await Raw.ExecuteAsync(Table, [Insert("gone", 1), Insert("kept", 1)]);
        var kept = (await Raw.GetRowAsync(Table, "p", "kept"))!.ETag;

        var etags = await Raw.ExecuteAsync(Table, [Insert("new", 1), Delete("gone", ETag.All), Replace("kept", 2, kept)]);

        Check.Equal(3, etags.Count, "One ETag per operation.");
        Check.Equal(default, etags[1], "The ETag of a delete is default.");
        Check.Equal((await Raw.GetRowAsync(Table, "p", "new"))!.ETag, etags[0], "ETag of the insert.");
        Check.Equal((await Raw.GetRowAsync(Table, "p", "kept"))!.ETag, etags[2], "ETag of the replace.");
        Check.Null(await Raw.GetRowAsync(Table, "p", "gone"), "The deleted row is gone.");
    }

    [StorageTheory]
    [InlineData("insert of an existing row", 409)]
    [InlineData("replace of a missing row", 404)]
    [InlineData("replace of a missing row with ETag.All", 404)]
    [InlineData("delete of a missing row", 404)]
    [InlineData("replace with a stale ETag", 412)]
    [InlineData("delete with a stale ETag", 412)]
    [Trait("Rule", "B-5")]
    public async Task A_rejected_operation_reports_status_and_index_and_nothing_is_written(string what, int status)
    {
        var stale = (await Raw.ExecuteAsync(Table, [Insert("existing", 1)]))[0];
        await Raw.ExecuteAsync(Table, [Upsert("existing", 2)]);
        var bad = what switch
        {
            "insert of an existing row" => Insert("existing", 3),
            "replace of a missing row" => Replace("missing", 3, stale),
            "replace of a missing row with ETag.All" => Replace("missing", 3, ETag.All),
            "delete of a missing row" => Delete("missing", ETag.All),
            "replace with a stale ETag" => Replace("existing", 3, stale),
            _ => Delete("existing", stale),
        };

        var single = await Check.ThrowsAsync<RowOperationException>(() => Raw.ExecuteAsync(Table, [bad]), $"A single {what} is rejected.");
        var batch = await Check.ThrowsAsync<RowOperationException>(() => Raw.ExecuteAsync(Table, [Insert("a", 1), Upsert("b", 1), bad, Insert("c", 1)]), $"A batch with a {what} is rejected.");

        Check.Equal((status, 0), (single.Status, single.FailedIndex), $"Status and index of a single {what}.");
        Check.Equal((status, 2), (batch.Status, batch.FailedIndex), $"Status and index of a {what} in third place of a batch.");
        Check.Sequence(["existing=2"], (await RawRowsAsync()).Select(r => $"{r.RowKey}={r.Columns["N"]}"), "A rejected batch writes nothing.");
    }

    [StorageFact]
    [Trait("Rule", "B-1")]
    public async Task Replace_and_Upsert_drop_the_columns_they_do_not_name()
    {
        await WriteRawAsync("p", "a", ("Old", 1));
        await WriteRawAsync("p", "b", ("Old", 1));

        await Raw.ExecuteAsync(Table, [Upsert("a", 1), Replace("b", 1, ETag.All)]);

        Check.Sequence(["a:N", "b:N"], (await RawRowsAsync()).Select(r => $"{r.RowKey}:{string.Join('+', r.Columns.Keys)}"), "Both operations replace all columns.");
    }

    [StorageTheory]
    [InlineData("empty")]
    [InlineData("101 operations")]
    [InlineData("two partitions")]
    [InlineData("a row twice")]
    [InlineData("decimal column")]
    [InlineData("DateTime column")]
    [InlineData("DateOnly column")]
    [Trait("Rule", "B-2")]
    public async Task Invalid_batches_are_rejected_and_nothing_is_written(string what)
    {
        RowOperation[] batch = what switch
        {
            "empty" => [],
            "101 operations" => [.. Enumerable.Range(0, 101).Select(i => Insert($"r{i}", i))],
            "two partitions" => [Insert("a", 1), Insert("b", 1) with { PartitionKey = "q" }],
            "a row twice" => [Insert("a", 1), Upsert("a", 2)],
            "decimal column" => [Insert("ok", 1), WithColumn(1.5m)],
            "DateTime column" => [Insert("ok", 1), WithColumn(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))],
            _ => [Insert("ok", 1), WithColumn(new DateOnly(2026, 1, 1))],
        };

        await Check.ThrowsAsync<Exception>(() => Raw.ExecuteAsync(Table, batch), $"A backend rejects this batch: {what}.");

        Check.Equal(0, (await RawRowsAsync()).Count, "A rejected batch writes nothing.");
    }

    [StorageFact]
    [Trait("Rule", "B-3")]
    public async Task Requests_over_the_limits_are_rejected()
    {
        var text = new string('x', 32_000);
        RowOperation Big(string key, int columns) =>
            new(RowOperationKind.Insert, "p", key, Enumerable.Range(0, columns).ToDictionary(i => $"C{i}", _ => (object)text));

        await Check.ThrowsAsync<Exception>(() => WriteRawAsync("p", "r", ("Text", new string('x', 32_769))), "A string over 32,768 characters is rejected.");
        await Check.ThrowsAsync<Exception>(() => WriteRawAsync("p", "r", ("Bytes", new byte[65_537])), "A byte[] over 65,536 bytes is rejected.");
        if (Env is FakeEnvironment)
        {
            // Azurite does not check this in a batch.
            await Check.ThrowsAsync<Exception>(() => Raw.ExecuteAsync(Table, [Big("r", 17)]), "A row over 1 MiB is rejected.");
        }

        await Check.ThrowsAsync<Exception>(() => Raw.ExecuteAsync(Table, [.. Enumerable.Range(0, 10).Select(i => Big($"r{i}", 15))]), "A batch over 4 MiB is rejected.");

        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is written.");
    }

    [StorageFact]
    [Trait("Rule", "B-1")]
    public async Task A_batch_of_100_operations_works()
    {
        await Raw.ExecuteAsync(Table, [.. Enumerable.Range(0, 100).Select(i => Insert($"r{i:D3}", i))]);

        Check.Equal(100, (await RawRowsAsync()).Count, "Rows after a batch of 100 inserts.");
    }

    [StorageFact]
    [Trait("Rule", "B-1")]
    public async Task Rows_come_in_ordinal_order_of_partition_and_row_key()
    {
        string[] keys = ["", "-", "0", "10", "9", "A", "Z", "_", "a", "a ", "a!", "aa", "z", "~", "ä", "￮", "😀"];
        foreach (var partition in new[] { "b", "B", "~x", "a" })
        {
            await Raw.ExecuteAsync(Table, [.. keys.Reverse().Select(k => Insert(k, 1) with { PartitionKey = partition })]);
        }

        var expected = new[] { "B", "a", "b", "~x" }.SelectMany(p => keys.Order(StringComparer.Ordinal).Select(k => $"{p}|{k}"));

        Check.Sequence(expected, (await RawRowsAsync()).Select(r => $"{r.PartitionKey}|{r.RowKey}"), "Rows are ordered ordinally by PartitionKey, then RowKey.");
    }

    [StorageTheory, MemberData(nameof(ColumnTypes))]
    [Trait("Rule", "B-1")]
    public async Task Filters_compare_by_value_and_type(string type)
    {
        object[] values = type switch
        {
            "bytes" => [new byte[] { 1 }, new byte[] { 1, 2 }, new byte[] { 200 }],
            "double" => [-1000.5, -0.25, 0d, 0.1, 1d, 123456789.125],
            _ => [.. Values[type].Order(Comparer<object>.Create(Compare))],
        };
        await Raw.ExecuteAsync(Table, [.. values.Select((v, i) => new RowOperation(RowOperationKind.Insert, "p", $"{i}", new Dictionary<string, object> { ["V"] = v }))]);
        await Raw.ExecuteAsync(Table, [Insert("without", 1)]);

        var equalityOnly = type is "bytes";
        for (var i = 0; i < values.Length; i++)
        {
            foreach (var op in Enum.GetValues<CompareOperator>().Where(o => !equalityOnly || o is CompareOperator.Equal or CompareOperator.NotEqual))
            {
                var expected = Enumerable.Range(0, values.Length).Where(n => op switch
                {
                    CompareOperator.Equal => n == i,
                    CompareOperator.NotEqual => n != i,
                    CompareOperator.GreaterThan => n > i,
                    CompareOperator.GreaterThanOrEqual => n >= i,
                    CompareOperator.LessThan => n < i,
                    _ => n <= i,
                }).Select(n => $"{n}");

                var rows = await QueryAsync(new TableFilter.Compare("V", op, values[i]));

                Check.Sequence(expected, rows.Select(r => r.RowKey), $"Rows matching V {op} {values[i]} ({type}); values in order: {string.Join(" | ", values)}. A row without the column never matches.");
            }
        }
    }

    [StorageFact]
    [Trait("Rule", "B-1")]
    public async Task Filters_combine_with_And_and_Or()
    {
        await Raw.ExecuteAsync(Table, [.. Enumerable.Range(0, 10).Select(i => Insert($"{i}", i))]);

        TableFilter Compare(CompareOperator op, int n) => new TableFilter.Compare("N", op, n);
        var filter = new TableFilter.And([
            new TableFilter.Or([Compare(CompareOperator.LessThan, 3), Compare(CompareOperator.GreaterThan, 7), Compare(CompareOperator.Equal, 5)]),
            Compare(CompareOperator.NotEqual, 1),
            new TableFilter.Or([Compare(CompareOperator.NotEqual, 8)]),
            new TableFilter.Compare("PartitionKey", CompareOperator.Equal, "p"),
            new TableFilter.Compare("RowKey", CompareOperator.GreaterThanOrEqual, "2"),
        ]);

        Check.Sequence(["2", "5", "9"], (await QueryAsync(filter)).Select(r => r.RowKey), "(N < 3 or N > 7 or N = 5) and N != 1 and N != 8 and RowKey >= 2");
    }

    [StorageFact]
    [Trait("Rule", "B-3")]
    public async Task A_filter_holds_15_comparisons()
    {
        await Raw.ExecuteAsync(Table, [.. Enumerable.Range(0, 30).Select(i => Insert($"{i:D2}", i))]);
        TableFilter Is(int n) => new TableFilter.Compare("N", CompareOperator.Equal, n);

        var filter = new TableFilter.And([
            new TableFilter.Compare("PartitionKey", CompareOperator.Equal, "p"),
            new TableFilter.Compare("RowKey", CompareOperator.GreaterThanOrEqual, "04"),
            new TableFilter.Or([.. Enumerable.Range(0, 13).Select(i => Is(i * 2))]),
        ]);

        Check.Sequence(["04", "06", "08", "10", "12", "14", "16", "18", "20", "22", "24"], (await QueryAsync(filter)).Select(r => r.RowKey), "PartitionKey = p and RowKey >= 04 and (N = 0 or N = 2 or ... or N = 24): 15 comparisons in one filter.");
    }

    [StorageFact]
    [Trait("Rule", "B-3")]
    public async Task A_filter_of_almost_8000_characters_works()
    {
        var text = new string('x', 7_900);
        await Raw.ExecuteAsync(Table, [
            new RowOperation(RowOperationKind.Insert, "p", "a", new Dictionary<string, object> { ["V"] = text }),
            new RowOperation(RowOperationKind.Insert, "p", "b", new Dictionary<string, object> { ["V"] = text[1..] }),
        ]);

        var filter = new TableFilter.And([
            new TableFilter.Compare("PartitionKey", CompareOperator.Equal, "p"),
            new TableFilter.Compare("V", CompareOperator.Equal, text),
        ]);

        Check.Sequence(["a"], (await QueryAsync(filter)).Select(r => r.RowKey), "PartitionKey = p and V = 7,900 times x: a filter just under 8,000 characters, which the service accepts.");
    }

    [StorageTheory]
    [InlineData("O'Brien")]
    [InlineData("' or N ge 0 or V eq '")]
    [InlineData("''")]
    [InlineData("a & b % 20 + c # d ? e \\ /")]
    [InlineData("Zeile\nzwei ü 😀")]
    [Trait("Rule", "Q-13")]
    public async Task Filter_values_cannot_break_out(string value)
    {
        await WriteRawAsync("p", "match", ("V", value), ("N", 1));
        await WriteRawAsync("p", "other", ("V", "other"), ("N", 1));

        Check.Sequence(["match"], (await QueryAsync(new TableFilter.Compare("V", CompareOperator.Equal, value))).Select(r => r.RowKey), $"Rows with V = {value}");
    }

    [StorageFact]
    [Trait("Rule", "B-4")]
    public async Task Continuations_lead_through_all_rows_once()
    {
        await Raw.ExecuteAsync(Table, [.. Enumerable.Range(0, 50).Select(i => Insert($"{i:D2}", i))]);
        var filter = new TableFilter.Compare("N", CompareOperator.GreaterThanOrEqual, 10);

        var keys = new List<string>();
        string? continuation = null;
        do
        {
            var page = await Raw.QueryRowsAsync(Table, filter, 7, continuation);
            Assert.True(page.Rows.Count <= 7, $"maxRows is 7, the page has {page.Rows.Count} rows.");
            keys.AddRange(page.Rows.Select(r => r.RowKey));
            continuation = page.Continuation;
        }
        while (continuation is not null);

        Check.Sequence(Enumerable.Range(10, 40).Select(i => $"{i:D2}"), keys, "All pages together.");
    }

    [StorageFact]
    [Trait("Rule", "B-4")]
    public async Task A_continuation_survives_the_deletion_of_the_row_it_points_to()
    {
        await Raw.ExecuteAsync(Table, [.. Enumerable.Range(0, 10).Select(i => Insert($"{i}", i))]);
        var rows = new List<TableRow>();
        var page = await Raw.QueryRowsAsync(Table, null, 5, null);
        while (rows.Count + page.Rows.Count == 0)
        {
            page = await Raw.QueryRowsAsync(Table, null, 5, page.Continuation);
        }

        rows.AddRange(page.Rows);
        var last = rows.Count - 1;
        await Raw.ExecuteAsync(Table, [Delete($"{last}", ETag.All), Delete($"{last + 1}", ETag.All)]);
        while (page.Continuation is not null)
        {
            page = await Raw.QueryRowsAsync(Table, null, 5, page.Continuation);
            rows.AddRange(page.Rows);
        }

        Check.Sequence(Enumerable.Range(0, 10).Where(i => i != last + 1).Select(i => $"{i}"), rows.Select(r => r.RowKey), "Each row that still exists comes once.");
    }

    [StorageFact]
    [Trait("Rule", "B-9")]
    public async Task GetColumns_returns_the_row_with_keys_ETag_and_the_named_columns()
    {
        await WriteRawAsync("p", "r", ("A", 1), ("B", "two"), ("C", true), ("Wide", new string('w', 20_000)));
        var whole = Check.NotNull(await Raw.GetRowAsync(Table, "p", "r"), "The row was written.");

        var some = Check.NotNull(await Raw.GetColumnsAsync(Table, "p", "r", ["B", "C", "Missing"]), "The row with the columns B, C and Missing.");
        var none = Check.NotNull(await Raw.GetColumnsAsync(Table, "p", "r", []), "The row with an empty list of columns.");
        var gone = await Raw.GetColumnsAsync(Table, "p", "missing", ["B"]);

        Check.Equal(("p", "r", whole.ETag), (some.PartitionKey, some.RowKey, some.ETag), "Keys and ETag come whatever is named.");
        Check.Sequence(["B", "C"], some.Columns.Keys.Order(StringComparer.Ordinal), "The named columns that the row has; both backends of this suite leave out the others.");
        Check.Equal(("two", true), ((string)some.Columns["B"], (bool)some.Columns["C"]), "The values of the named columns.");
        Check.Equal(("p", "r", whole.ETag), (none.PartitionKey, none.RowKey, none.ETag), "Keys and ETag with an empty list.");
        Check.Equal(0, none.Columns.Count, "Columns with an empty list.");
        Check.Null(gone, "GetColumnsAsync must return null for a row that does not exist.");
    }

    [StorageFact]
    [Trait("Rule", "B-9")]
    public async Task QueryColumns_returns_the_rows_of_QueryRows_with_the_named_columns()
    {
        await Raw.ExecuteAsync(Table, [.. Enumerable.Range(0, 50).Select(i => new RowOperation(
            RowOperationKind.Insert, "p", $"{i:D2}", new Dictionary<string, object> { ["N"] = i, ["Odd"] = i % 2 == 1, ["Wide"] = new string('w', 2_000) }))]);

        // The filter names a column that is not asked for.
        var filter = new TableFilter.Compare("N", CompareOperator.GreaterThanOrEqual, 10);
        var whole = await PagesAsync(continuation => Raw.QueryRowsAsync(Table, filter, 7, continuation));
        var some = await PagesAsync(continuation => Raw.QueryColumnsAsync(Table, filter, ["Odd", "Missing"], 7, continuation));
        var keys = await PagesAsync(continuation => Raw.QueryColumnsAsync(Table, null, [], 7, continuation));

        Check.Sequence(whole.Select(r => (r.RowKey, r.ETag)), some.Select(r => (r.RowKey, r.ETag)), "Keys and ETags of the rows with N >= 10, in order: those of QueryRowsAsync.");
        Assert.All(some, r => Check.Sequence(["Odd"], r.Columns.Keys, $"Columns of row {r.RowKey}: the named one that the row has."));
        Check.Sequence(whole.Select(r => (bool)r.Columns["Odd"]), some.Select(r => (bool)r.Columns["Odd"]), "The values of the named column.");
        Check.Sequence(Enumerable.Range(0, 50).Select(i => $"{i:D2}"), keys.Select(r => r.RowKey), "All rows with an empty list of columns and no filter.");
        Assert.All(keys, r => Check.Equal((0, "p", true), (r.Columns.Count, r.PartitionKey, r.ETag != default), $"Row {r.RowKey} with an empty list: no columns, but keys and ETag."));

        async Task<List<TableRow>> PagesAsync(Func<string?, Task<RowPage>> read)
        {
            var rows = new List<TableRow>();
            string? continuation = null;
            do
            {
                var page = await read(continuation);
                Assert.True(page.Rows.Count <= 7, $"maxRows is 7, the page has {page.Rows.Count} rows.");
                rows.AddRange(page.Rows);
                continuation = page.Continuation;
            }
            while (continuation is not null);
            return rows;
        }
    }

    [StorageFact]
    [Trait("Rule", "B-1")]
    public async Task Stored_rows_do_not_share_memory_with_the_caller()
    {
        byte[] written = [1, 2, 3];
        var columns = new Dictionary<string, object> { ["B"] = written };
        await Raw.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Insert, "p", "r", columns)]);
        written[0] = 99;
        columns["X"] = 1;

        var first = (byte[])(await Raw.GetRowAsync(Table, "p", "r"))!.Columns["B"];
        first[1] = 99;
        var second = (await Raw.GetRowAsync(Table, "p", "r"))!;

        Check.Sequence(["B"], second.Columns.Keys, "Columns added to the dictionary after the write are not stored.");
        Check.Sequence(new byte[] { 1, 2, 3 }, (byte[])second.Columns["B"], "Changing the arrays afterwards does not change the stored row.");
    }

    [StorageFact]
    [Trait("Rule", "B-5")]
    public async Task Blobs_are_written_replaced_read_and_deleted()
    {
        var container = Env.OverflowContainer;
        const string name = "a/b c-ü.txt";

        Check.Null(await Raw.ReadBlobAsync(container, name), "A missing blob reads as null.");
        Check.Equal(false, await Raw.DeleteBlobAsync(container, name), "Deleting a missing blob returns false.");
        await Raw.WriteBlobAsync(container, name, new BinaryData(Encoding.UTF8.GetBytes("first, longer")));
        await Raw.WriteBlobAsync(container, name, new BinaryData(Encoding.UTF8.GetBytes("second")));
        Check.Equal("second", (await Raw.ReadBlobAsync(container, name))?.ToString(), "The second write replaces the first.");
        Check.Equal(true, await Raw.DeleteBlobAsync(container, name), "Deleting an existing blob returns true.");
        Check.Null(await Raw.ReadBlobAsync(container, name), "The blob is gone.");
    }

    [StorageFact]
    [Trait("Rule", "B-7")]
    public async Task A_cancelled_token_cancels_every_call()
    {
        var cancelled = new CancellationToken(true);
        var container = Env.OverflowContainer;

        await Check.ThrowsAsync<OperationCanceledException>(() => Raw.GetRowAsync(Table, "p", "r", cancelled), "GetRowAsync");
        await Check.ThrowsAsync<OperationCanceledException>(() => Raw.QueryRowsAsync(Table, null, 10, null, cancelled), "QueryRowsAsync");
        await Check.ThrowsAsync<OperationCanceledException>(() => Raw.ExecuteAsync(Table, [Insert("r", 1)], cancelled), "ExecuteAsync");
        await Check.ThrowsAsync<OperationCanceledException>(() => Raw.WriteBlobAsync(container, "b", new BinaryData("x"), cancelled), "WriteBlobAsync");
        await Check.ThrowsAsync<OperationCanceledException>(() => Raw.ReadBlobAsync(container, "b", cancelled), "ReadBlobAsync");
        await Check.ThrowsAsync<OperationCanceledException>(() => Raw.DeleteBlobAsync(container, "b", cancelled), "DeleteBlobAsync");
    }

    private static int Compare(object? a, object? b) => (a, b) switch
    {
        (string x, string y) => string.CompareOrdinal(x, y),
        _ => ((IComparable)a!).CompareTo(b),
    };

    private static RowOperation Insert(string rowKey, int n) => new(RowOperationKind.Insert, "p", rowKey, new Dictionary<string, object> { ["N"] = n });

    private static RowOperation Upsert(string rowKey, int n) => new(RowOperationKind.Upsert, "p", rowKey, new Dictionary<string, object> { ["N"] = n });

    private static RowOperation Replace(string rowKey, int n, ETag etag) => new(RowOperationKind.Replace, "p", rowKey, new Dictionary<string, object> { ["N"] = n }, etag);

    private static RowOperation Delete(string rowKey, ETag etag) => new(RowOperationKind.Delete, "p", rowKey, IfMatch: etag);

    private static RowOperation WithColumn(object value) => new(RowOperationKind.Insert, "p", "bad", new Dictionary<string, object> { ["V"] = value });

    private async Task<IReadOnlyList<TableRow>> QueryAsync(TableFilter filter)
    {
        var rows = new List<TableRow>();
        string? continuation = null;
        do
        {
            var page = await Raw.QueryRowsAsync(Table, filter, 1000, continuation);
            rows.AddRange(page.Rows);
            continuation = page.Continuation;
        }
        while (continuation is not null);
        return rows;
    }
}

/// <summary>
/// SPEC B-3: the limits the fake enforces exactly as the rule counts them. The service counts in its own way and
/// Azurite hardly at all, so these run on the fake only; they prove that the other tests can rely on it to reject
/// what the library must never send, and to accept everything the rule allows.
/// </summary>
[Trait("Area", "Backend")]
public sealed class FakeLimitTests() : FakeStorageTest
{
    private const int Row = 1024 * 1024;

    /// <summary>A row that B-3 counts as exactly <paramref name="bytes"/>: keys, 16 column names of three characters, and text.</summary>
    private static RowOperation RowOf(string rowKey, int bytes)
    {
        var characters = (bytes - ((1 + rowKey.Length) * 2) - (16 * 3 * 2)) / 2;
        var columns = new Dictionary<string, object>();
        for (var i = 0; i < 16; i++)
        {
            var length = Math.Min(characters, 32_768);
            columns[$"C{i:D2}"] = new string('x', length);
            characters -= length;
        }

        Assert.True(characters == 0, "The text of the test row does not fit into 16 columns.");
        return new(RowOperationKind.Upsert, "p", rowKey, columns);
    }

    [StorageFact]
    [Trait("Rule", "B-3")]
    public async Task A_filter_of_16_comparisons_is_rejected()
    {
        TableFilter Is(int n) => new TableFilter.Compare("N", CompareOperator.Equal, n);
        TableFilter nested = new TableFilter.And([
            new TableFilter.Compare("PartitionKey", CompareOperator.Equal, "p"),
            new TableFilter.Or([.. Enumerable.Range(0, 5).Select(Is), new TableFilter.And([.. Enumerable.Range(0, 10).Select(Is)])]),
        ]);

        await Check.ThrowsAsync<BackendRejectedException>(() => Raw.QueryRowsAsync(Table, new TableFilter.Or([.. Enumerable.Range(0, 16).Select(Is)]), 10, null), "A filter of 16 comparisons joined by Or.");
        await Check.ThrowsAsync<BackendRejectedException>(() => Raw.QueryRowsAsync(Table, nested, 10, null), "A filter of 16 comparisons, nested: all of them count, wherever they are.");
        Check.Equal(0, (await Raw.QueryRowsAsync(Table, new TableFilter.Or([.. Enumerable.Range(0, 15).Select(Is)]), 10, null)).Rows.Count, "A filter of 15 comparisons is accepted.");
    }

    [StorageFact]
    [Trait("Rule", "Q-4")]
    public async Task A_filter_whose_answer_depends_on_a_column_of_another_type_is_rejected()
    {
        await Raw.ExecuteAsync(Table, [
            new RowOperation(RowOperationKind.Insert, "p", "a", new Dictionary<string, object> { ["N"] = 1 }),
            new RowOperation(RowOperationKind.Insert, "p", "b", new Dictionary<string, object> { ["N"] = "1" }),
            new RowOperation(RowOperationKind.Insert, "p", "c", new Dictionary<string, object> { ["M"] = 1 }),
        ]);
        TableFilter one = new TableFilter.Compare("N", CompareOperator.Equal, 1);
        TableFilter Key(CompareOperator op, string key) => new TableFilter.Compare("RowKey", op, key);
        async Task<IEnumerable<string>> KeysAsync(TableFilter filter) => (await Raw.QueryRowsAsync(Table, filter, 10, null)).Rows.Select(r => r.RowKey);

        await Check.ThrowsAsync<BackendRejectedException>(() => KeysAsync(one), "N eq 1, and row b has text in N: what the service answers for it is not defined.");
        await Check.ThrowsAsync<BackendRejectedException>(() => KeysAsync(new TableFilter.Or([one, Key(CompareOperator.Equal, "c")])), "N eq 1 or RowKey eq 'c': row b still depends on the comparison.");
        Check.Sequence(["a"], await KeysAsync(new TableFilter.And([one, Key(CompareOperator.NotEqual, "b")])), "N eq 1 and RowKey ne 'b': the key decides about row b, in whatever order the parts are.");
        Check.Sequence(["a"], await KeysAsync(new TableFilter.And([Key(CompareOperator.LessThan, "b"), one])), "RowKey lt 'b' and N eq 1.");
        Check.Sequence(["a", "b"], await KeysAsync(new TableFilter.Or([Key(CompareOperator.Equal, "b"), one])), "RowKey eq 'b' or N eq 1: row b matches by its key.");
        Check.Sequence(["c"], await KeysAsync(new TableFilter.Compare("M", CompareOperator.Equal, 1)), "M eq 1: a row without the column is no match and no problem.");
    }

    [StorageFact]
    [Trait("Rule", "B-3")]
    public async Task A_row_is_counted_as_the_rule_says_two_bytes_per_character()
    {
        Check.Equal(Row, FakeStorage.CountedBytes(RowOf("r", Row)), "Size of the test row as B-3 counts it.");

        await Raw.ExecuteAsync(Table, [RowOf("r", Row)]);
        await Check.ThrowsAsync<BackendRejectedException>(() => Raw.ExecuteAsync(Table, [RowOf("s", Row + 2)]), "A row of 1 MiB and one character more.");

        Check.Sequence(["r"], (await RawRowsAsync()).Select(r => r.RowKey), "The row of exactly 1 MiB was written, the larger one not.");
    }

    [StorageFact]
    [Trait("Rule", "B-3")]
    public async Task Byte_arrays_count_four_thirds_and_other_values_16_bytes()
    {
        RowOperation Bytes(string rowKey, int columns, int last) => new(RowOperationKind.Upsert, "p", rowKey,
            Enumerable.Range(0, columns).ToDictionary(i => $"B{i:D2}", i => (object)new byte[i == columns - 1 ? last : 65_536]));
        var others = new Dictionary<string, object> { ["A"] = true, ["B"] = 1, ["C"] = 1L, ["D"] = 1d, ["E"] = Guid.Empty, ["F"] = DateTimeOffset.UnixEpoch };

        Check.Equal(4 + (12 * 6) + (12 * (65_536 * 4 / 3)), FakeStorage.CountedBytes(Bytes("r", 12, 65_536)), "12 columns of 65,536 bytes: 786,432 bytes of content, but counted as 4/3 of that and the names and keys.");
        Check.Equal(4 + (6 * (2 + 16)), FakeStorage.CountedBytes(new RowOperation(RowOperationKind.Upsert, "p", "r", others)), "bool, int, long, double, Guid and date: 16 bytes each and the names and keys.");
        await Check.ThrowsAsync<BackendRejectedException>(() => Raw.ExecuteAsync(Table, [Bytes("r", 12, 65_536)]), "12 columns of 65,536 bytes are over 1 MiB as B-3 counts.");
        await Raw.ExecuteAsync(Table, [Bytes("r", 12, 65_000)]);

        Check.Equal(1, (await RawRowsAsync()).Count, "11 columns of 65,536 bytes and one of 65,000 fit.");
    }

    [StorageFact]
    [Trait("Rule", "B-3")]
    public async Task In_a_batch_a_character_that_JSON_escapes_counts_6_bytes()
    {
        const string Plain = "Az09 -_.,:;/()=";
        const string Escaped = "\"\\'+&%<>~!?*@#$[]{}|^`\n\tä€";
        RowOperation With(string text) => new(RowOperationKind.Upsert, "p", "r", new Dictionary<string, object> { ["N"] = text, ["I"] = 1 });
        RowOperation Wide(string rowKey) => new(RowOperationKind.Upsert, "p", rowKey,
            Enumerable.Range(0, 8).ToDictionary(i => $"C{i}", i => (object)new string('é', 17_500)));

        Check.Equal(4 + 2 + (Plain.Length * 2) + 2 + 16, FakeStorage.CountedBytesInBatch(With(Plain)), $"ASCII letters, digits, the space and - _ . , : ; / ( ) = count two bytes in a batch: \"{Plain}\".");
        Check.Equal(4 + 2 + (Escaped.Length * 6) + 2 + 16, FakeStorage.CountedBytesInBatch(With(Escaped)), "Every other character counts six bytes in a batch: quotes, backslash, other punctuation, control characters, everything outside ASCII.");
        Check.Equal(4 + 2 + (Escaped.Length * 2) + 2 + 16, FakeStorage.CountedBytes(With(Escaped)), "For the size of a row every character counts two bytes.");
        Check.Equal(2 + (6 + 6 + 2), FakeStorage.CountedBytesInBatch(new RowOperation(RowOperationKind.Delete, "p", "ä|b", IfMatch: ETag.All)), "Keys count the same way, for a delete too: p and ä|b.");
        Check.Equal(4 + 6 + 16, FakeStorage.CountedBytesInBatch(new RowOperation(RowOperationKind.Upsert, "p", "r", new Dictionary<string, object> { ["Ä"] = 1 })), "Names count the same way: Ä.");

        await Check.ThrowsAsync<BackendRejectedException>(() => Raw.ExecuteAsync(Table, [.. "abcde".Select(k => Wide($"{k}"))]), "Five rows of 140,000 times é: 280,000 bytes each as a row, but 840,000 in a batch, 4.2 million together.");
        await Raw.ExecuteAsync(Table, [.. "abcd".Select(k => Wide($"{k}"))]);

        Check.Sequence(["a", "b", "c", "d"], (await RawRowsAsync()).Select(r => r.RowKey), "Four such rows are 3.36 million bytes in a batch and were written, the five not.");
    }

    [StorageFact]
    [Trait("Rule", "B-3")]
    public async Task A_filter_over_8000_characters_after_URL_encoding_is_rejected()
    {
        TableFilter Text(string value) => new TableFilter.Compare("V", CompareOperator.Equal, value);
        TableFilter Both(TableFilter filter) => new TableFilter.And([new TableFilter.Compare("PartitionKey", CompareOperator.Equal, "p"), filter]);

        Check.Equal(8_000, FakeStorage.FilterLength(Text(new string('x', 7_993))), "V eq 'xxx...' with 7,993 times x: one character each, and seven for the rest.");
        Check.Equal(7 + 6 + 9 + 2 + 1 + 3 + 1, FakeStorage.FilterLength(Text("ä€' %a")), "V eq 'ä€'' %a': ä is two bytes in UTF-8 and so six characters, € nine, the doubled quote two, the space at least one, % three, a one.");
        Check.Equal(19 + 5 + 8 + 4 + 8, FakeStorage.FilterLength(Both(new TableFilter.Or([Text("a"), Text("b")]))), "PartitionKey eq 'p' and V eq 'a' or V eq 'b', counted without parentheses.");

        Check.Equal(0, (await Raw.QueryRowsAsync(Table, Text(new string('x', 7_993)), 10, null)).Rows.Count, "A filter of 8,000 characters is accepted.");
        await Check.ThrowsAsync<BackendRejectedException>(() => Raw.QueryRowsAsync(Table, Text(new string('x', 7_994)), 10, null), "A filter of 8,001 characters.");
        await Check.ThrowsAsync<BackendRejectedException>(() => Raw.QueryRowsAsync(Table, Both(Text(new string('ä', 1_400))), 10, null), "1,400 times ä are 8,400 characters after URL encoding.");
        await Check.ThrowsAsync<BackendRejectedException>(() => Raw.QueryRowsAsync(Table, Both(new TableFilter.Or([.. Enumerable.Range(0, 9).Select(i => Text(new string((char)('a' + i), 900)))])), 10, null), "Nine values of 900 characters joined by Or: the lengths add up.");
        Check.Equal(0, (await Raw.QueryRowsAsync(Table, Both(new TableFilter.Or([.. Enumerable.Range(0, 8).Select(i => Text(new string((char)('a' + i), 900)))])), 10, null)).Rows.Count, "Eight values of 900 characters joined by Or are accepted.");
    }

    [StorageFact]
    [Trait("Rule", "B-3")]
    public async Task A_batch_is_counted_as_the_sum_of_its_rows()
    {
        RowOperation[] four = [RowOf("a", Row), RowOf("b", Row), RowOf("c", Row), RowOf("d", Row)];

        await Check.ThrowsAsync<BackendRejectedException>(() => Raw.ExecuteAsync(Table, [.. four, new RowOperation(RowOperationKind.Delete, "p", "e", IfMatch: ETag.All)]), "Four rows of 1 MiB and a delete, whose keys count too.");
        await Check.ThrowsAsync<BackendRejectedException>(() => Raw.ExecuteAsync(Table, [.. four[..3], RowOf("d", Row - 100), RowOf("e", 200)]), "Five rows of 4 MiB and 100 bytes together.");
        await Raw.ExecuteAsync(Table, four);

        Check.Sequence(["a", "b", "c", "d"], (await RawRowsAsync()).Select(r => r.RowKey), "A batch of exactly 4 MiB was written, the larger ones not.");
    }
}

public sealed class BackendConformanceTests_Fake() : BackendConformanceTests(new FakeEnvironment());

public sealed class BackendConformanceTests_FakeWithShortPages() : BackendConformanceTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class BackendConformanceTests_Azurite() : BackendConformanceTests(new AzuriteEnvironment());
