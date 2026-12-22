using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.KeysTables;

/// <summary>SPEC K-7 and K-9: a store with RawKeys() reads and writes PartitionKey and RowKey as they are.</summary>
[Trait("Area", "RawKeys")]
public abstract class RawKeyTests(StorageEnvironment environment) : StorageTest(environment)
{
    /// <summary>Azurite takes keys of at most 512 characters (L-1); Table Storage and the fake 1,024.</summary>
    private int MaxKeyLength => Env is FakeEnvironment ? 1024 : 512;

    private IStore<RawRow> Rows => Host<RawRow>(RawRow.Declare).Store<RawRow>();

    [StorageTheory]
    [InlineData("tu|t1|u1", "2518000000000000000|0d3c7ad2a8e94b6f8a4d6a3a1c2b9e7f")] // imagelogtimeline
    [InlineData("user:u-1", "0d3c7ad2a8e94b6f8a4d6a3a1c2b9e7f")] // tenantmemberships
    [InlineData("tenant|t1", "bs1|scene1")]
    [InlineData("email", "ann+newsletter@example.com")]
    [InlineData("img:abc", "t1|u1|2518|x")]
    [InlineData("a b", " leading and trailing ")]
    [InlineData("O'Brien", "it's")]
    [InlineData("100%", "50%25")]
    [InlineData("(kind)", "(a)")]
    [InlineData("Größe", "aä€😀")]
    [InlineData("a,b;c", "x=1&y=2")]
    [InlineData("{a}", "[b]<c>\"d\"")]
    [Trait("Rule", "K-7")]
    public async Task Keys_are_stored_and_found_exactly_as_given(string partitionKey, string rowKey)
    {
        var rows = Rows;

        await rows.AddAsync(new RawRow(partitionKey, rowKey) { Text = "one" });

        var raw = Assert.Single(await RawRowsAsync());
        Check.Equal((partitionKey, rowKey), (raw.PartitionKey, raw.RowKey), "PartitionKey and RowKey of the row are the texts of the record (K-7).");
        var read = Check.NotNull(await rows.In(partitionKey).GetAsync(rowKey), "GetAsync with the same texts.");
        Check.Equal(new RawRow(partitionKey, rowKey) { Text = "one" }, read.Value, "The record.");
        Check.Sequence([rowKey], (await rows.In(partitionKey).Query().ToListAsync()).Select(r => r.Value.Rk), "Query of the partition.");
        Check.Sequence([rowKey], (await rows.In(partitionKey).Query().Where(r => r.Rk == rowKey).ToListAsync()).Select(r => r.Value.Rk), "Query by the key.");
        Check.Sequence([(partitionKey, rowKey)], (await rows.QueryAllPartitions().Where(r => r.Pk == partitionKey).AllowScan().ToListAsync()).Select(r => (r.Value.Pk, r.Value.Rk)), "Scan by the partition.");
        await rows.In(partitionKey).ModifyAsync(rowKey, r => r with { Number = 7 });
        Check.Equal(true, await rows.In(partitionKey).DeleteAsync(rowKey), "DeleteAsync finds the row.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is left.");
    }

    [StorageFact]
    [Trait("Rule", "K-7")]
    [Trait("Rule", "M-8")]
    public async Task A_row_of_other_code_is_read_and_written_back_in_place()
    {
        await WriteRawAsync("user:u-1", "t1|member", ("Text", "legacy"), ("Role", "Admin"));
        var rows = Rows;

        var read = Check.NotNull(await rows.In("user:u-1").GetAsync("t1|member"), "The row other code wrote, read with its keys.");
        Check.Equal(("user:u-1", "t1|member", "legacy"), (read.Value.Pk, read.Value.Rk, read.Value.Text), "Keys restored from the row (M-8), Text from its column.");

        await rows.UpsertAsync(read.Value with { Text = "changed" });
        await rows.In("user:u-1").ModifyAsync("t1|member", r => r with { Number = 2 });

        var row = Assert.Single(await RawRowsAsync());
        Check.Equal(("user:u-1", "t1|member", "changed", 2), (row.PartitionKey, row.RowKey, row.Columns["Text"], row.Columns["Number"]), "The same row was changed: no second row under an encoded key.");
        await Check.ThrowsAsync<DuplicateKeyException>(() => rows.AddAsync(new RawRow("user:u-1", "t1|member")), "AddAsync sees the existing row.");
    }

    public static TheoryData<string, string> ForbiddenKeys => new()
    {
        { "a/b", "slash" }, { "a\\b", "backslash" }, { "a#b", "hash" }, { "a?b", "question mark" },
        { "a\tb", "tab" }, { "a\nb", "line feed" }, { "a\u0000b", "NUL" }, { "a\u007fb", "DEL" }, { "a\u0085b", "C1 control" },
        { "~a", "reserved first character" }, { "äa", "first character behind ~" }, { "\u007f", "DEL first" }, { "😀", "emoji first" },
        { "a\ud83d", "half a surrogate pair" }, { "\udc00a", "low surrogate alone" },
        { "", "empty" }, { "   ", "whitespace" },
    };

    [StorageTheory]
    [MemberData(nameof(ForbiddenKeys))]
    [Trait("Rule", "K-7")]
    [Trait("Rule", "B-3")]
    public async Task Keys_that_table_storage_or_the_library_cannot_take_are_an_ArgumentException_and_nothing_is_written(string key, string what)
    {
        var host = Host<RawRow>(RawRow.Declare);
        var rows = host.Store<RawRow>();

        await Check.ThrowsAsync<ArgumentException>(() => rows.AddAsync(new RawRow("p", key)), $"AddAsync with a RowKey with {what}.");
        await Check.ThrowsAsync<ArgumentException>(() => rows.UpsertAsync(new RawRow(key, "r")), $"UpsertAsync with a PartitionKey with {what}.");
        await Check.ThrowsAsync<ArgumentException>(() => rows.In("p").GetAsync(key), $"GetAsync with a RowKey with {what}.");
        await Check.ThrowsAsync<ArgumentException>(() => rows.In("p").DeleteAsync(key), $"DeleteAsync with a RowKey with {what}.");
        Check.Throws<ArgumentException>(() => rows.In(key), $"In() with a PartitionKey with {what}.");
        Check.Throws<ArgumentException>(() => rows.In("p").BeginUnitOfWork().Add(new RawRow("p", key)), $"A unit of work with a RowKey with {what}.");

        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing was written.");
        if (Env is FakeEnvironment)
        {
            Assert.True(host.Fake.Calls.Count == 0, $"The key is refused before the backend is called, never by it (K-7):{Environment.NewLine}{host.Fake.Log}");
        }
    }

    [StorageFact]
    [Trait("Rule", "K-7")]
    [Trait("Rule", "K-1")]
    public async Task The_longest_key_works_and_one_character_more_is_an_ArgumentException()
    {
        var rows = Rows;
        var longest = new string('k', MaxKeyLength - 1) + "|";

        await rows.AddAsync(new RawRow(longest, longest) { Number = 1 });

        Check.Equal(1, Check.NotNull(await rows.In(longest).GetAsync(longest), $"A key of {MaxKeyLength} characters.").Value.Number, "The record.");
        Check.Sequence([longest], (await rows.In(longest).Query().Where(r => r.Rk.StartsWith(longest)).ToListAsync()).Select(r => r.Value.Rk), "A key range of the longest key.");
        var tooLong = new string('k', 1025);
        await Check.ThrowsAsync<ArgumentException>(() => rows.AddAsync(new RawRow("p", tooLong)), "A RowKey of 1,025 characters.");
        await Check.ThrowsAsync<ArgumentException>(() => rows.AddAsync(new RawRow(tooLong, "r")), "A PartitionKey of 1,025 characters.");
        Check.Equal(0, (await rows.In("p").Query().Where(r => r.Rk == tooLong).ToListAsync()).Count, "A condition on a key that cannot exist matches nothing and does not throw.");
    }

    /// <summary>Keys chosen so that ordinal order, culture order and the order of the library's own encoding all differ.</summary>
    private static readonly string[] Unordered = ["b", "a", "B", "a b", "a|b", "a!", "a}", "ab", "10", "9", "Z~", "zä", "a😀", "(x", " x", "a.", "a:b", "a_b", "a{b", "A"];

    [StorageFact]
    [Trait("Rule", "K-9")]
    [Trait("Rule", "Q-5")]
    [Trait("Rule", "Q-9")]
    public async Task Records_order_by_the_ordinal_order_of_the_raw_keys()
    {
        var rows = Rows;
        foreach (var key in Unordered)
        {
            await rows.AddAsync(new RawRow("p|1", key));
            await rows.AddAsync(new RawRow(key, "r"));
        }

        var expected = Unordered.Order(StringComparer.Ordinal).ToList();

        Check.Sequence(expected, (await rows.In("p|1").Query().ToListAsync()).Select(r => r.Value.Rk), "Key order within a partition is the ordinal order of the RowKeys (K-9).");
        Check.Sequence(expected, (await rows.In("p|1").Query().OrderBy(r => r.Rk).ToListAsync()).Select(r => r.Value.Rk), "OrderBy the key.");
        Check.Sequence(expected, (await rows.In("p|1").Query().AllPagesAsync(3)).Select(r => r.Value.Rk), "Pages of 3 follow the same order and show each record once (Q-9).");
        var partitions = (await rows.QueryAllPartitions().Where(r => r.Rk == "r").AllowScan().AllPagesAsync(4)).Select(r => r.Value.Pk).ToList();
        Check.Sequence(expected, partitions, "A scan orders by the ordinal order of the PartitionKeys (Q-6, K-9).");
        Check.Equal(Unordered.Length * 2, await rows.QueryAllPartitions().AllowScan().CountAsync(), "CountAsync of the table.");
    }

    public static TheoryData<string> Bounds => ["a", "a ", "a!", "a|", "a|b", "a}", "ab", "B", "Z~", "zä", "9", "", "a😀", "zzz", " "];

    [StorageTheory]
    [MemberData(nameof(Bounds))]
    [Trait("Rule", "K-9")]
    [Trait("Rule", "Q-2")]
    [Trait("Rule", "Q-7")]
    public async Task Conditions_on_a_raw_key_return_what_ordinal_comparison_says(string bound)
    {
        var rows = Rows;
        foreach (var key in Unordered)
        {
            await rows.AddAsync(new RawRow("p", key));
        }

        var partition = rows.In("p");
        var sorted = Unordered.Order(StringComparer.Ordinal).ToList();
        async Task<List<string>> KeysAsync(IStoreQuery<RawRow> query) => [.. (await query.ToListAsync()).Select(r => r.Value.Rk)];

        Check.Sequence(sorted.Where(k => string.CompareOrdinal(k, bound) > 0), await KeysAsync(partition.Query().Where(r => string.CompareOrdinal(r.Rk, bound) > 0)), $"Rk > '{bound}'.");
        Check.Sequence(sorted.Where(k => string.CompareOrdinal(k, bound) >= 0), await KeysAsync(partition.Query().Where(r => string.CompareOrdinal(r.Rk, bound) >= 0)), $"Rk >= '{bound}'.");
        Check.Sequence(sorted.Where(k => string.CompareOrdinal(k, bound) < 0), await KeysAsync(partition.Query().Where(r => string.CompareOrdinal(r.Rk, bound) < 0)), $"Rk < '{bound}'.");
        Check.Sequence(sorted.Where(k => string.CompareOrdinal(k, bound) <= 0), await KeysAsync(partition.Query().Where(r => string.CompareOrdinal(r.Rk, bound) <= 0)), $"Rk <= '{bound}'.");
        Check.Sequence(sorted.Where(k => k.StartsWith(bound, StringComparison.Ordinal)), await KeysAsync(partition.Query().Where(r => r.Rk.StartsWith(bound))), $"Rk.StartsWith('{bound}').");
        Check.Sequence(sorted.Where(k => k == bound), await KeysAsync(partition.Query().Where(r => r.Rk == bound)), $"Rk == '{bound}'.");
        Check.Sequence(sorted.Where(k => k != bound), await KeysAsync(partition.Query().Where(r => r.Rk != bound)), $"Rk != '{bound}'.");
        Check.Sequence(
            sorted.Where(k => string.CompareOrdinal(k, bound) > 0 && string.CompareOrdinal(k, "b") < 0),
            await KeysAsync(partition.Query().Where(r => string.CompareOrdinal(r.Rk, bound) > 0 && string.CompareOrdinal(r.Rk, "b") < 0)), $"'{bound}' < Rk < 'b'.");
        if (bound.Length > 0)
        {
            Check.Equal(AccessPath.PointRead, partition.Query().Where(r => r.Rk == bound).Explain().Path, "Equality on the key is a point read (Q-7).");
            Check.Equal(AccessPath.KeyRange, partition.Query().Where(r => r.Rk.StartsWith(bound)).Explain().Path, "StartsWith on the key is a key range (Q-7).");
        }
    }

    [StorageTheory]
    [InlineData("a/b")]
    [InlineData("a\nb")]
    [InlineData("~x")]
    [InlineData("a?")]
    [InlineData("O'Brien' or PartitionKey ne '")]
    [Trait("Rule", "K-7")]
    [Trait("Rule", "Q-13")]
    public async Task Conditions_with_values_no_key_can_have_match_nothing_and_never_reach_the_backend_as_keys(string value)
    {
        var rows = Rows;
        await rows.AddAsync(new RawRow("p", "a"));
        await rows.AddAsync(new RawRow("q", "a"));

        Check.Equal(0, (await rows.In("p").Query().Where(r => r.Rk == value).ToListAsync()).Count, $"Rk == '{value}'.");
        Check.Equal(0, (await rows.In("p").Query().Where(r => r.Rk.StartsWith(value)).ToListAsync()).Count, $"Rk.StartsWith('{value}').");
        Check.Equal(0, (await rows.QueryAllPartitions().Where(r => r.Pk == value).AllowScan().ToListAsync()).Count, $"Pk == '{value}'.");
        Check.Equal(2, (await rows.QueryAllPartitions().Where(r => r.Pk != value).AllowScan().ToListAsync()).Count, $"Pk != '{value}'.");
        Check.Equal(1, (await rows.In("p").Query().Where(r => string.CompareOrdinal(r.Rk, value) < 0 || string.CompareOrdinal(r.Rk, value) > 0).ToListAsync()).Count, $"Rk below or above '{value}'.");
    }

    [StorageFact]
    [Trait("Rule", "K-7")]
    [Trait("Rule", "K-5")]
    [Trait("Rule", "I-1")]
    [Trait("Rule", "I-10")]
    [Trait("Rule", "N-7")]
    public async Task Indexes_claims_and_newest_first_work_on_raw_keys_and_their_rows_never_show_as_records()
    {
        var host = Host<RawRow>(RawRow.DeclareWithIndexes);
        var rows = host.Store<RawRow>();
        string[] keys = ["a|1", "a;2", "(3)", "b)4", "z~5"];
        foreach (var (key, i) in keys.Select((k, i) => (k, i)))
        {
            await rows.AddAsync(new RawRow(i % 2 == 0 ? "tu|t1|u1" : "tu|t1;u2)", key) { City = i < 3 ? "Ulm" : "Bonn", Text = $"text {i}", Mail = $"M{i}@Example.com " });
            Time.Advance(TimeSpan.FromSeconds(1));
        }

        Check.Sequence(["(3)", "a|1"], (await rows.In("tu|t1|u1").Query().Where(r => r.City == "Ulm").ToListAsync()).Select(r => r.Value.Rk), "An index query returns the records in key order (Q-5).");
        Check.Equal(AccessPath.Index, rows.In("tu|t1|u1").Query().Where(r => r.City == "Ulm").Explain().Path, "It uses the index.");
        Check.Sequence(["z~5", "(3)", "a|1"], (await rows.In("tu|t1|u1").Query().OrderBy(r => r.City).AllPagesAsync(1)).Select(r => r.Value.Rk), "OrderBy an index, paged one by one: Bonn, then Ulm in key order.");
        Check.Equal("a;2", (await rows.In("tu|t1;u2)").FindByUniqueAsync("Text", "text 1"))?.Value.Rk, "FindByUniqueAsync within the partition.");
        Check.Equal(("tu|t1;u2)", "b)4"), (await rows.FindByUniqueAsync("Mail", "m3@example.com")) is { } found ? (found.Value.Pk, found.Value.Rk) : default, "FindByUniqueAsync across partitions (I-10).");
        Check.Sequence(keys.Reverse(), (await rows.QueryAllPartitions().NewestFirst().AllPagesAsync(2)).Select(r => r.Value.Rk), "Newest first across partitions, paged (N-7).");
        Check.Sequence(["z~5", "(3)", "a|1"], (await rows.In("tu|t1|u1").LatestAsync(10)).Items.Select(r => r.Value.Rk), "Newest first within a partition.");
        await Check.ThrowsAsync<UniqueConstraintException>(() => rows.AddAsync(new RawRow("other", "x") { Mail = "m0@example.com" }), "The global unique value is taken (I-4, I-10).");
        await Check.ThrowsAsync<UniqueConstraintException>(() => rows.AddAsync(new RawRow("tu|t1|u1", "x") { Text = "text 0" }), "The unique value of the partition is taken (I-4).");

        Check.Sequence(keys.Order(StringComparer.Ordinal), (await rows.QueryAllPartitions().AllowScan().ToListAsync()).Select(r => r.Value.Rk).Order(StringComparer.Ordinal), "A scan shows the records and none of the library's rows (K-5).");
        Check.Equal(3, await rows.In("tu|t1|u1").Query().CountAsync(), "CountAsync of a partition counts records only.");

        foreach (var record in await rows.QueryAllPartitions().AllowScan().ToListAsync())
        {
            await rows.In(record.Value.Pk).DeleteAsync(record.Value.Rk);
        }

        Check.Equal(0, (await RawRowsAsync()).Count, "Deleting the records removes every index row, claim and listing row.");
    }

    [StorageFact]
    [Trait("Rule", "K-7")]
    [Trait("Rule", "G-5")]
    public async Task ReindexAsync_gives_rows_of_other_code_their_index_rows_and_claims()
    {
        await WriteRawAsync("user:u-1", "t|1", ("City", "Ulm"), ("Mail", "Ann@Example.com"), ("Text", "a"));
        await WriteRawAsync("user:u-1", "t|2", ("City", "Bonn"), ("Mail", "bob@example.com"), ("Text", "b"));
        await WriteRawAsync("user:u-2", "(t)3", ("City", "Ulm"), ("Text", "a"));

        Check.Equal(3, await Env.ReindexAsync<RawRow>(s => s.AddStore<RawRow>(Table, RawRow.DeclareWithIndexes)), "ReindexAsync returns the number of records read.");

        var rows = Host<RawRow>(RawRow.DeclareWithIndexes).Store<RawRow>();
        Check.Equal("t|1", (await rows.FindByUniqueAsync("Mail", " ann@example.com"))?.Value.Rk, "The claim of a row that other code wrote.");
        Check.Sequence(["t|1"], (await rows.In("user:u-1").Query().Where(r => r.City == "Ulm").ToListAsync()).Select(r => r.Value.Rk), "Its index row.");
        Check.Equal(3, (await rows.QueryAllPartitions().NewestFirst().AllowScan().ToListAsync()).Count, "Its listing row (N-9).");
        var before = (await RawRowsAsync()).Select(r => (r.PartitionKey, r.RowKey, r.ETag)).ToList();
        Check.Equal(3, await Env.ReindexAsync<RawRow>(s => s.AddStore<RawRow>(Table, RawRow.DeclareWithIndexes)), "Second ReindexAsync.");
        Check.Sequence(before, (await RawRowsAsync()).Select(r => (r.PartitionKey, r.RowKey, r.ETag)), "Running it twice changes nothing (G-5).");
    }

    [StorageFact]
    [Trait("Rule", "K-7")]
    [Trait("Rule", "U-1")]
    [Trait("Rule", "M-6")]
    [Trait("Rule", "W-4")]
    public async Task Units_of_work_overflow_and_modify_work_on_raw_keys()
    {
        var rows = Rows;
        var large = new string('ä', 40_000);
        await WriteRawAsync("tu|t|u", "old|1", ("Text", "legacy"), ("Extra", "kept"));

        await rows.In("tu|t|u").BeginUnitOfWork()
            .Add(new RawRow("tu|t|u", "new|1") { Text = large })
            .Upsert(new RawRow("tu|t|u", "new;2") { Number = 2 })
            .Delete<RawRow>("missing|3")
            .CommitAsync();
        await rows.In("tu|t|u").ModifyAsync("old|1", r => r with { Number = 5 });

        Check.Equal(large, (await rows.In("tu|t|u").GetAsync("new|1"))?.Value.Text, "A value in an overflow blob (M-6).");
        var old = Check.NotNull(await Raw.GetRowAsync(Table, "tu|t|u", "old|1"), "The row of other code.");
        Check.Equal(("kept", 5), (old.Columns["Extra"], old.Columns["Number"]), "ModifyAsync keeps columns that belong to no property (W-4).");
        Check.Throws<ArgumentException>(() => rows.In("tu|t|u").BeginUnitOfWork().Add(new RawRow("tu|t|x", "a")), "A value of another partition (U-4).");
        Check.Sequence(["new;2", "new|1", "old|1"], (await rows.In("tu|t|u").Query().ToListAsync()).Select(r => r.Value.Rk), "The records of the partition.");
    }

    [StorageFact]
    [Trait("Rule", "K-7")]
    [Trait("Rule", "K-6")]
    public async Task Raw_keys_are_case_sensitive_and_a_key_property_may_differ_from_its_column()
    {
        var rows = Rows;
        await rows.AddAsync(new RawRow("P", "a") { Number = 1 });
        await rows.AddAsync(new RawRow("p", "A") { Number = 2 });

        Check.Null(await rows.In("p").GetAsync("a"), "(p, a) does not exist: keys are case-sensitive (K-6).");
        Check.Equal(2, (await rows.In("p").GetAsync("A"))?.Value.Number, "(p, A).");
        await Check.ThrowsAsync<InvalidOperationException>(() => rows.In("p").ModifyAsync("A", r => r with { Rk = "B" }), "ModifyAsync cannot change the key (W-3).");
    }

    [StorageFact]
    [Trait("Rule", "K-12")]
    public async Task A_store_that_switches_to_raw_keys_no_longer_finds_keys_the_library_encoded()
    {
        var encoded = Host(s => s.AddStore<Note>(Table, Note.Declare)).Store<Note>();
        await encoded.AddAsync(new Note("tu|t1", "a:b", "encoded"));
        await encoded.AddAsync(new Note("plain", "verbatim-key_1.x@y", "verbatim"));
        var raw = Host(s => s.AddStore<Note>(Table, b => b.RawKeys().Partition(x => x.Folder).Key(x => x.Id))).Store<Note>();

        Check.Equal("verbatim", (await raw.In("plain").GetAsync("verbatim-key_1.x@y"))?.Value.Text, "Keys of the characters of K-3 are the same in both forms: no migration needed.");
        Check.Null(await raw.In("tu|t1").GetAsync("a:b"), "A key the library encoded is another RowKey than the raw one: switching is a data migration (K-12).");
        Check.Equal("encoded", (await encoded.In("tu|t1").GetAsync("a:b"))?.Value.Text, "The encoding store still finds it.");
    }
}

public sealed class RawKeyTests_Fake() : RawKeyTests(new FakeEnvironment());

public sealed class RawKeyTests_FakeWithShortPages() : RawKeyTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Category", "Azurite")]
public sealed class RawKeyTests_Azurite() : RawKeyTests(new AzuriteEnvironment());
