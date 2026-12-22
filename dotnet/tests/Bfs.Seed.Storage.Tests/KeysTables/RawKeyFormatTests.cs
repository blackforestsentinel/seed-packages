using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.KeysTables;

/// <summary>SPEC K-8: raw keys composed of several properties with PartitionFormat and KeyFormat.</summary>
[Trait("Area", "RawKeys")]
public abstract class RawKeyFormatTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static readonly Guid First = Guid.Parse("0d3c7ad2-a8e9-4b6f-8a4d-6a3a1c2b9e7f");
    private static readonly Guid Second = Guid.Parse("1d3c7ad2-a8e9-4b6f-8a4d-6a3a1c2b9e7f");

    private IStore<TimelineEntry> Timeline => Host<TimelineEntry>(TimelineEntry.Declare).Store<TimelineEntry>();

    [StorageFact]
    [Trait("Rule", "K-8")]
    public async Task Keys_are_composed_as_the_format_says()
    {
        var timeline = Timeline;

        await timeline.AddAsync(new TimelineEntry("t1", "u1", 2518, First) { Prompt = "Ein Leuchtturm" });

        var row = Assert.Single(await RawRowsAsync());
        Check.Equal(("tu|t1|u1", "0000000000000002518|0d3c7ad2a8e94b6f8a4d6a3a1c2b9e7f"), (row.PartitionKey, row.RowKey), "PartitionKey \"tu|{0}|{1}\" and RowKey \"{0:D19}|{1:N}\".");
        var read = Check.NotNull(await timeline.In(Key.Of("t1", "u1")).GetAsync(Key.Of(2518L, First)), "GetAsync with the parts.");
        Check.Equal("Ein Leuchtturm", read.Value.Prompt, "The record.");
        Check.NotNull(await timeline.In(Key.Of("t1", "u1")).GetAsync(Key.Of(2518, First)), "int is accepted for a long part (K-1).");
        Check.Throws<ArgumentException>(() => timeline.In("tu|t1|u1"), "The composed text is not the key of two parts (K-1).");
        Check.Throws<ArgumentException>(() => timeline.In(Key.Of("t1", "u1", "x")), "Three parts for two (K-1).");
        await Check.ThrowsAsync<ArgumentException>(() => timeline.In(Key.Of("t1", "u1")).GetAsync(Key.Of("2518", First)), "A string for a long part (K-1).");
    }

    [StorageFact]
    [Trait("Rule", "K-8")]
    [Trait("Rule", "M-8")]
    [Trait("Rule", "K-9")]
    public async Task Rows_of_other_code_are_read_with_their_properties_taken_from_the_keys()
    {
        // As TimeLineItem writes them: no column is named like a property of the record.
        await WriteRawAsync("tu|t1|u1", $"0000000000000002518|{First:N}", ("Prompt", "newer"));
        await WriteRawAsync("tu|t1|u1", $"0000000000000002519|{Second:N}", ("Prompt", "older"));
        await WriteRawAsync("tu|t1|u2", $"0000000000000000001|{First:N}", ("Prompt", "other user"));
        var timeline = Timeline;

        var page = await timeline.In(Key.Of("t1", "u1")).Query().PageAsync(1);

        var newest = Assert.Single(page.Items).Value;
        Check.Equal(new TimelineEntry("t1", "u1", 2518, First) { Prompt = "newer" }, newest, "TakeLast(1): the first row of the partition, with TenantId, UserId, ReverseTicks and Id restored from the keys (M-8).");
        Assert.NotNull(page.Cursor);
        Check.Sequence(["older"], (await timeline.In(Key.Of("t1", "u1")).Query().PageAsync(5, page.Cursor)).Items.Select(i => i.Value.Prompt), "The next page.");

        // Conditions on parts of the keys must find rows without the columns too.
        Check.Sequence(["newer", "older"], (await timeline.QueryAllPartitions().Where(e => e.UserId == "u1").AllowScan().ToListAsync()).Select(i => i.Value.Prompt), "UserId == u1 across partitions.");
        Check.Sequence(["newer", "other user"], (await timeline.QueryAllPartitions().Where(e => e.Id == First).AllowScan().ToListAsync()).Select(i => i.Value.Prompt), "Id == First across partitions.");
        Check.Sequence(["older"], (await timeline.In(Key.Of("t1", "u1")).Query().Where(e => e.Id == Second).ToListAsync()).Select(i => i.Value.Prompt), "Id == Second in a partition: the second part of the key alone.");
        Check.Sequence(["older"], (await timeline.In(Key.Of("t1", "u1")).Query().Where(e => e.ReverseTicks > 2518).ToListAsync()).Select(i => i.Value.Prompt), "ReverseTicks > 2518.");
        Check.Sequence(["newer"], (await timeline.In(Key.Of("t1", "u1")).Query().Where(e => e.ReverseTicks == 2518).ToListAsync()).Select(i => i.Value.Prompt), "ReverseTicks == 2518.");
        Check.Equal(AccessPath.KeyRange, timeline.In(Key.Of("t1", "u1")).Query().Where(e => e.ReverseTicks == 2518).Explain().Path, "Equality on the leading part is a key range (Q-7).");
        Check.Equal(AccessPath.KeyRange, timeline.In(Key.Of("t1", "u1")).Query().Where(e => e.ReverseTicks > 2518).Explain().Path, "A range on the leading part is a key range (Q-7).");
        Check.Equal(AccessPath.PointRead, timeline.In(Key.Of("t1", "u1")).Query().Where(e => e.ReverseTicks == 2518 && e.Id == First).Explain().Path, "Equality on all parts is a point read (Q-7).");
        Check.Sequence(["newer"], (await timeline.In(Key.Of("t1", "u1")).Query().Where(e => e.ReverseTicks == 2518 && e.Id == First).ToListAsync()).Select(i => i.Value.Prompt), "The point read.");

        await timeline.UpsertAsync(newest with { Prompt = "renamed" });
        Check.Equal(3, (await RawRowsAsync()).Count, "Writing a record back changes its row and creates no other.");
        Check.Equal("renamed", (await Raw.GetRowAsync(Table, "tu|t1|u1", $"0000000000000002518|{First:N}"))?.Columns["Prompt"], "The row of the other code.");
    }

    [StorageFact]
    [Trait("Rule", "K-8")]
    [Trait("Rule", "K-2")]
    public async Task A_part_that_contains_the_text_behind_its_place_is_an_ArgumentException()
    {
        var host = Host<Pair>(s => s.RawKeys().PartitionFormat("x|{0}|{1}", x => x.A, x => x.B).KeyFormat("{0}::{1}", x => x.C, x => x.D));
        var pairs = host.Store<Pair>();

        await Check.ThrowsAsync<ArgumentException>(() => pairs.AddAsync(new Pair("a|b", "c", "k", "v")), "(\"a|b\", \"c\") would be the key of (\"a\", \"b|c\").");
        await Check.ThrowsAsync<ArgumentException>(() => pairs.AddAsync(new Pair("a", "c", "k:", "v")), "\"k:\" before \"::\" would end one character early.");
        await Check.ThrowsAsync<ArgumentException>(() => pairs.AddAsync(new Pair("a", "c", "k::k", "v")), "\"k::k\" contains \"::\".");
        Check.Throws<ArgumentException>(() => pairs.In(Key.Of("a|", "c")), "In() with a part that contains the separator.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing was written.");

        // The last part has nothing behind it, so it may contain anything a key may.
        await pairs.AddAsync(new Pair("a", "b|c", "k:k", "v::w:"));
        var row = Assert.Single(await RawRowsAsync());
        Check.Equal(("x|a|b|c", "k:k::v::w:"), (row.PartitionKey, row.RowKey), "The keys.");
        await Raw.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Replace, row.PartitionKey, row.RowKey, new Dictionary<string, object>(), Azure.ETag.All)]);
        Check.Equal(new Pair("a", "b|c", "k:k", "v::w:"), (await pairs.QueryAllPartitions().AllowScan().ToListAsync()).Single().Value, "The keys are taken apart at the first separator, which gives the parts back (M-8).");
        Check.Equal(0, (await pairs.In(Key.Of("a", "b|c")).Query().Where(p => p.C == "k::k").ToListAsync()).Count, "A condition with a value no part can have matches nothing.");
    }

    [StorageFact]
    [Trait("Rule", "K-8")]
    [Trait("Rule", "M-8")]
    public async Task Parts_of_every_type_are_written_as_documented_and_read_back()
    {
        var at = new DateTime(2026, 6, 1, 12, 34, 56, DateTimeKind.Utc).AddTicks(1234567);
        var store = Host<Typed>(Typed.Declare).Store<Typed>();
        var value = new Typed(First, -42, 7, true, Status.Open, new DateOnly(2026, 6, 1), at, new DateTimeOffset(at).ToOffset(TimeSpan.FromHours(2)));

        await store.AddAsync(value);

        var row = Assert.Single(await RawRowsAsync());
        Check.Equal("g:0d3c7ad2-a8e9-4b6f-8a4d-6a3a1c2b9e7f|i:-00042|l:7|b:True", row.PartitionKey, "Guid as D, int as D5, long, bool.");
        Check.Equal("e:Open|d:2026-06-01|h:2026060112|o:2026-06-01T12:34:56.1234567Z", row.RowKey, "Enum by name, DateOnly, DateTime in a custom format, DateTimeOffset in UTC.");
        await Raw.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Replace, row.PartitionKey, row.RowKey, new Dictionary<string, object>(), Azure.ETag.All)]);
        var restored = (await store.QueryAllPartitions().AllowScan().ToListAsync()).Single().Value;
        Check.Equal(value with { Hour = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc), At = new DateTimeOffset(at) }, restored, "All parts restored from the keys; the hour format keeps the hour only.");
        Check.Equal(DateTimeKind.Utc, restored.Hour.Kind, "A DateTime from a key is UTC (M-3).");
        Check.NotNull(await store.In(Key.Of(First, -42, 7L, true)).GetAsync(Key.Of(Status.Open, new DateOnly(2026, 6, 1), at.ToLocalTime(), new DateTimeOffset(at))), "GetAsync with the values; a local DateTime is converted (M-3).");
    }

    [StorageTheory]
    [InlineData("g:0D3C7AD2-A8E9-4B6F-8A4D-6A3A1C2B9E7F|i:-00042|l:7|b:True", "upper-case Guid")]
    [InlineData("g:0d3c7ad2a8e94b6f8a4d6a3a1c2b9e7f|i:-00042|l:7|b:True", "Guid in another format")]
    [InlineData("g:0d3c7ad2-a8e9-4b6f-8a4d-6a3a1c2b9e7f|i:-42|l:7|b:True", "number without its width")]
    [InlineData("g:0d3c7ad2-a8e9-4b6f-8a4d-6a3a1c2b9e7f|i:-00042|l:07|b:True", "number with leading zero")]
    [InlineData("g:0d3c7ad2-a8e9-4b6f-8a4d-6a3a1c2b9e7f|i:-00042|l:7|b:true", "bool in lower case")]
    [InlineData("g:0d3c7ad2-a8e9-4b6f-8a4d-6a3a1c2b9e7f|i:-00042|l:7", "a part missing")]
    [InlineData("x:0d3c7ad2-a8e9-4b6f-8a4d-6a3a1c2b9e7f|i:-00042|l:7|b:True", "another beginning")]
    [Trait("Rule", "K-8")]
    [Trait("Rule", "M-8")]
    public async Task A_key_the_format_does_not_write_restores_no_properties(string partitionKey, string what)
    {
        await WriteRawAsync(partitionKey, "e:Open|d:2026-06-01|h:2026060112|o:2026-06-01T12:34:56.1234567Z");
        var store = Host<Typed>(Typed.Declare).Store<Typed>();

        var read = (await store.QueryAllPartitions().AllowScan().ToListAsync()).Single().Value;

        Check.Equal((Guid.Empty, 0, 0L, false), (read.Id, read.Number, read.Size, read.Flag), $"A PartitionKey with {what} is not of this format: its parts stay at their defaults, like any missing column (M-5).");
        Check.Equal(Status.Open, read.Status, "The RowKey is of the format and restores its parts.");
    }

    [StorageFact]
    [Trait("Rule", "K-9")]
    [Trait("Rule", "Q-5")]
    public async Task OrderBy_the_key_is_only_allowed_where_key_order_is_the_order_of_the_property()
    {
        var numbers = Host(s => s.AddStore<Counted>(Table, b => b.RawKeys().SinglePartition("all|1").Key(x => x.Number))).Store<Counted>();
        foreach (var number in new[] { 9, 10, 100, -5 })
        {
            await numbers.AddAsync(new Counted(number));
        }

        Check.Sequence([-5, 10, 100, 9], (await numbers.In("all|1").Query().ToListAsync()).Select(r => r.Value.Number), "Numbers without a width order as their text does (K-9).");
        Check.Throws<NotSupportedException>(() => numbers.In("all|1").Query().OrderBy(x => x.Number), "OrderBy a raw key that is not a plain string (Q-5).");
        Check.Sequence([-5, 9, 10, 100], (await numbers.In("all|1").Query().Where(x => x.Number < 1000).ToListAsync()).Select(r => r.Value.Number).Order(), "A range on such a key still finds the right records.");
        Check.Sequence([10, 100, 9], (await numbers.In("all|1").Query().Where(x => x.Number >= 9).ToListAsync()).Select(r => r.Value.Number), "Number >= 9, in key order.");

        var suffixed = Host(s => s.AddStore<RawRow>(Env.OtherTable, b => b.RawKeys().Partition(x => x.Pk).KeyFormat("{0}|", x => x.Rk))).Store<RawRow>();
        await suffixed.AddAsync(new RawRow("p", "ab"));
        await suffixed.AddAsync(new RawRow("p", "a"));
        Check.Sequence(["ab", "a"], (await suffixed.In("p").Query().ToListAsync()).Select(r => r.Value.Rk), "\"ab|\" sorts before \"a|\": the order of the keys, not of the property (K-9).");
        Check.Throws<NotSupportedException>(() => suffixed.In("p").Query().OrderBy(x => x.Rk), "OrderBy a key with text behind the property (Q-5).");
        Check.Sequence(["ab"], (await suffixed.In("p").Query().Where(x => string.CompareOrdinal(x.Rk, "a") > 0).ToListAsync()).Select(r => r.Value.Rk), "Rk > a.");
        Check.Sequence(["ab", "a"], (await suffixed.In("p").Query().Where(x => x.Rk.StartsWith("a")).ToListAsync()).Select(r => r.Value.Rk), "Rk.StartsWith(a).");
    }

    /// <summary>
    /// Property: for random parts, a key is either refused with an ArgumentException or taken apart into the same parts
    /// again, and different parts never share a key (K-2 for raw keys).
    /// </summary>
    [StorageTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [Trait("Rule", "K-8")]
    [Trait("Rule", "M-8")]
    public async Task Random_parts_are_refused_or_survive_the_way_through_the_key(int seed)
    {
        const string Alphabet = "ab|:; ~/ä😀_-.{}'%";
        var random = new Random(seed);
        var pairs = Host<Pair>(s => s.RawKeys().PartitionFormat("x|{0}|{1}", x => x.A, x => x.B).KeyFormat("{0}::{1}|", x => x.C, x => x.D)).Store<Pair>();
        string Part()
        {
            var runes = Alphabet.EnumerateRunes().ToArray();
            return string.Concat(Enumerable.Range(0, random.Next(1, 4)).Select(_ => runes[random.Next(runes.Length)].ToString()));
        }

        var accepted = new HashSet<Pair>();
        for (var step = 0; step < (Env is FakeEnvironment ? 150 : 40); step++)
        {
            var pair = new Pair(Part(), Part(), Part(), Part());
            var exception = await Check.Capture(() => pairs.UpsertAsync(pair));
            Assert.True(exception is null or ArgumentException, $"Seed {seed}, step {step}, {pair}: expected success or ArgumentException, got {exception}");
            if (exception is null)
            {
                accepted.Add(pair);
            }
        }

        var rows = await RawRowsAsync();
        Check.Equal(accepted.Count, rows.Count, $"Seed {seed}: every accepted value has a row of its own; different parts never share a key.");
        foreach (var row in rows)
        {
            await Raw.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Replace, row.PartitionKey, row.RowKey, new Dictionary<string, object>(), Azure.ETag.All)]);
        }

        var restored = (await pairs.QueryAllPartitions().AllowScan().ToListAsync()).Select(r => r.Value).ToHashSet();
        Assert.True(accepted.SetEquals(restored), $"Seed {seed}: the keys give back the parts they were made of. Missing: {string.Join(", ", accepted.Except(restored))}. Unexpected: {string.Join(", ", restored.Except(accepted))}");
    }

    /// <summary>
    /// Property: whatever key range the library derives from conditions on the parts of a raw key, the result is what
    /// the conditions say, in the order of the keys (Q-2, Q-5, K-9).
    /// </summary>
    [StorageTheory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [Trait("Rule", "K-9")]
    [Trait("Rule", "Q-2")]
    public async Task Random_conditions_on_the_parts_of_a_raw_key_return_what_they_say(int seed)
    {
        string[] values = ["a", "ab", "a b", "b", "B", "a.", "a-", "zz", "a_", "0", "10", "9", "aé", "a😀"];
        var random = new Random(seed);
        var pairs = Host<Pair>(s => s.RawKeys().PartitionFormat("x|{0}|{1}", x => x.A, x => x.B).KeyFormat("{0}::{1}|", x => x.C, x => x.D)).Store<Pair>();
        string Value() => values[random.Next(values.Length)];
        var all = new HashSet<Pair>();
        for (var i = 0; i < 40; i++)
        {
            var pair = new Pair(random.Next(2) == 0 ? "p" : "q", "1", Value(), Value());
            if (all.Add(pair))
            {
                await pairs.AddAsync(pair);
            }
        }

        static string KeyOf(Pair p) => $"{p.C}::{p.D}|";
        for (var step = 0; step < (Env is FakeEnvironment ? 60 : 15); step++)
        {
            var (c, d) = (Value(), Value());
            var kind = random.Next(8);
            var (query, expected) = kind switch
            {
                0 => (pairs.In(Key.Of("p", "1")).Query().Where(x => x.C == c), all.Where(x => x.A == "p" && x.C == c)),
                1 => (pairs.In(Key.Of("p", "1")).Query().Where(x => x.C == c && x.D == d), all.Where(x => x.A == "p" && x.C == c && x.D == d)),
                2 => (pairs.In(Key.Of("p", "1")).Query().Where(x => x.C.StartsWith(c)), all.Where(x => x.A == "p" && x.C.StartsWith(c, StringComparison.Ordinal))),
                3 => (pairs.In(Key.Of("q", "1")).Query().Where(x => string.CompareOrdinal(x.C, c) > 0), all.Where(x => x.A == "q" && string.CompareOrdinal(x.C, c) > 0)),
                4 => (pairs.In(Key.Of("q", "1")).Query().Where(x => string.CompareOrdinal(x.C, c) <= 0 && x.D != d), all.Where(x => x.A == "q" && string.CompareOrdinal(x.C, c) <= 0 && x.D != d)),
                5 => (pairs.In(Key.Of("p", "1")).Query().Where(x => x.D == d), all.Where(x => x.A == "p" && x.D == d)),
                6 => (pairs.In(Key.Of("p", "1")).Query().Where(x => x.C == c && x.D.StartsWith(d)), all.Where(x => x.A == "p" && x.C == c && x.D.StartsWith(d, StringComparison.Ordinal))),
                _ => (pairs.QueryAllPartitions().Where(x => x.C == c || x.D == d).AllowScan(), all.Where(x => x.C == c || x.D == d)),
            };

            var actual = (await query.ToListAsync()).Select(r => r.Value).ToList();

            Check.Sequence(
                expected.OrderBy(x => x.A, StringComparer.Ordinal).ThenBy(KeyOf, StringComparer.Ordinal), actual,
                $"Seed {seed}, step {step}, condition {kind} with C '{c}' and D '{d}' ({query.Explain().Path}).");
        }
    }

    public sealed record Pair(string A, string B, string C, string D);

    public sealed record Counted(int Number);

    public sealed record Typed(Guid Id, int Number, long Size, bool Flag, Status Status, DateOnly Day, DateTime Hour, DateTimeOffset At)
    {
        public static void Declare(StoreBuilder<Typed> store) => store.RawKeys()
            .PartitionFormat("g:{0}|i:{1:D5}|l:{2}|b:{3}", x => x.Id, x => x.Number, x => x.Size, x => x.Flag)
            .KeyFormat("e:{0}|d:{1}|h:{2:yyyyMMddHH}|o:{3}", x => x.Status, x => x.Day, x => x.Hour, x => x.At);
    }
}

public sealed class RawKeyFormatTests_Fake() : RawKeyFormatTests(new FakeEnvironment());

public sealed class RawKeyFormatTests_FakeWithShortPages() : RawKeyFormatTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Category", "Azurite")]
public sealed class RawKeyFormatTests_Azurite() : RawKeyFormatTests(new AzuriteEnvironment());
