using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.EdgeCases;

/// <summary>SPEC Q and B-3: conditions at the edges of their types, split filters, and pages.</summary>
[Trait("Area", "Queries")]
[Trait("Category", "EdgeCase")]
public abstract class QueryEdgeCaseTests(FakePaging? paging) : FakeStorageTest(paging)
{
    // Q-4, Q-9, Q-15, B-3: conditions split over several server queries whose results overlap

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "B-3")]
    [Trait("Rule", "Q-4")]
    [Trait("Rule", "Q-9")]
    [Trait("Rule", "Q-15")]
    public async Task Overlapping_conditions_split_over_several_queries_give_each_record_once(bool indexes)
    {
        var items = Enumerable.Range(0, 60).Select(i => new Item { Group = "g", Id = $"{i:D3}", Name = $"n{i % 7}", Number = i, Score = i % 4 == 0 ? null : i % 5 }).ToArray();
        var store = Host(s => s.AddStore<Item>(Table, indexes ? Item.DeclareWithIndexes : Item.Declare)).Store<Item>();
        await QueryTests.AddAllAsync(store.In("g"), items);
        Condition<Item> Window(int start) => new($"{start} <= Number < {start + 10}", x => x.Number >= start && x.Number < start + 10, x => x.Number >= start && x.Number < start + 10);
        Condition<Item> Below(int limit) => new($"Number < {limit}", x => x.Number < limit, x => x.Number < limit);
        Condition<Item> Keys(int start) => new($"{start:D3} <= Id < {start + 10:D3}", x => string.Compare(x.Id, $"{start:D3}") >= 0 && string.Compare(x.Id, $"{start + 10:D3}") < 0, x => string.CompareOrdinal(x.Id, $"{start:D3}") >= 0 && string.CompareOrdinal(x.Id, $"{start + 10:D3}") < 0);
        Condition<Item> Named(int n) => new($"Name == n{n}", x => x.Name == $"n{n}", x => x.Name == $"n{n}");
        var numbers = Enumerable.Range(0, 300).Select(i => i % 61).ToList();
        var cases = new (string What, Condition<Item> Condition)[]
        {
            ("20 windows of 10 numbers that overlap, joined by ||", Enumerable.Range(0, 20).Select(k => Window(k * 3)).Aggregate((a, b) => a.Or(b))),
            ("20 nested ranges Number < 3k, joined by ||", Enumerable.Range(1, 20).Select(k => Below(k * 3)).Aggregate((a, b) => a.Or(b))),
            ("20 windows of keys that overlap, joined by ||", Enumerable.Range(0, 20).Select(k => Keys(k * 3)).Aggregate((a, b) => a.Or(b))),
            ("windows of numbers and of keys and names, joined by ||", Enumerable.Range(0, 7).Select(k => Window(k * 7).Or(Keys(k * 8)).Or(Named(k))).Aggregate((a, b) => a.Or(b))),
            ("300 numbers with duplicates contain Number", new("300 numbers contain Number", x => numbers.Contains(x.Number), x => numbers.Contains(x.Number))),
            ("Score == null || 20 windows", Enumerable.Range(0, 20).Select(k => Window(k * 3)).Aggregate(new Condition<Item>("Score == null", x => x.Score == null, x => x.Score == null), (a, b) => a.Or(b))),
        };

        foreach (var (what, condition) in cases)
        {
            var because = $"{what}, {(indexes ? "with" : "without")} indexes";
            var query = store.In("g").Query().Where(condition.Expression);
            string[] expected = [.. items.Where(condition.Matches).Select(x => x.Id)];

            Check.Sequence(expected, (await query.ToListAsync()).Select(x => x.Value.Id), $"{because}: each match once, in key order.");
            Check.Equal(expected.Length, await query.CountAsync(), $"{because}: CountAsync.");
            foreach (var size in new[] { 1, 4, 1000 })
            {
                Check.Sequence(expected, await PagesAsync(query, size), $"{because}, in pages of {size}.");
            }

            if (indexes)
            {
                Check.Sequence(items.Where(condition.Matches).OrderBy(x => x.Number).Select(x => x.Id), (await query.OrderBy(x => x.Number).ToListAsync()).Select(x => x.Value.Id), $"{because}, OrderBy(Number).");
            }
        }
    }

    // Q-1, Q-2, Q-3: a property compared with a constant of a wider type

    [StorageFact]
    [Trait("Rule", "Q-2")]
    [Trait("Rule", "Q-3")]
    public async Task A_property_converted_to_a_wider_type_is_compared_without_losing_the_constant()
    {
        Item[] items =
        [
            new() { Group = "g", Id = "0", Number = int.MinValue, Score = null, Size = long.MinValue },
            new() { Group = "g", Id = "1", Number = -1, Score = -1, Size = -1 },
            new() { Group = "g", Id = "2", Number = 0, Score = 0, Size = 0 },
            new() { Group = "g", Id = "3", Number = 1, Score = 1, Size = 1 },
            new() { Group = "g", Id = "4", Number = 2, Score = 2, Size = 5_000_000_000 },
            new() { Group = "g", Id = "5", Number = int.MaxValue, Score = int.MaxValue, Size = long.MaxValue },
        ];
        var partition = Host<Item>(Item.DeclareWithIndexes).Store<Item>().In("g");
        await QueryTests.AddAllAsync(partition, items);
        // The comparisons below are useless in C# on purpose: the library must not narrow the constant into a match.
#pragma warning disable CS0652
        Expression<Func<Item, bool>>[] conditions =
        [
            x => x.Number < 1.5, x => x.Number == 1.5, x => x.Number > 1.5, x => x.Number > 3_000_000_000L, x => x.Number < -3_000_000_000L,
            x => x.Number == 4_294_967_297L, x => x.Number != 4_294_967_297L, x => x.Number <= 4_294_967_297L, x => x.Score == 4_294_967_297L, x => x.Score < 0.5,
            x => x.Number <= 0.5m, x => x.Size > 0.5, x => x.Size == 5_000_000_000.0, x => x.Number == long.MaxValue, x => (long)x.Number == 1L,
            x => (double)x.Size < 1e19, x => x.Number < double.PositiveInfinity, x => x.Score != double.NaN,
        ];
#pragma warning restore CS0652

        foreach (var condition in conditions)
        {
            string[] expected = [.. items.Where(condition.Compile()).Select(x => x.Id)];
            IReadOnlyList<Stored<Item>>? result = null;

            var exception = await Check.Capture(async () => result = await partition.Query().Where(condition).ToListAsync());

            Assert.True(exception is null or NotSupportedException, $"Where({condition}): a condition the library does not support is a NotSupportedException (Q-3), anything else must give the results of C# (Q-2). It threw: {exception}");
            if (result is not null)
            {
                Check.Sequence(expected, result.Select(x => x.Value.Id), $"Where({condition}) on Number int.MinValue, -1, 0, 1, 2, int.MaxValue: the results of C# (Q-2), where the constant is not narrowed to the type of the property.");
            }

            Check.Sequence(expected, (await partition.Query().Where(condition).AllowClientEvaluation().ToListAsync()).Select(x => x.Value.Id), $"Where({condition}) with AllowClientEvaluation().");
        }
    }

    // Q-2: doubles at their edges

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "Q-2")]
    public async Task Comparisons_with_NaN_infinities_and_zeros_give_the_results_of_CSharp(bool clientEvaluation)
    {
        double[] values = [0.0, -0.0, double.Epsilon, -double.Epsilon, 1.0, -1.0, double.MaxValue, double.MinValue, 0.1, 1e308];
        var readings = values.Select((value, i) => new Reading("g", $"{i:D2}", value, i % 3 == 0 ? null : value)).ToArray();
        var partition = Host<Reading>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Reading>().In("g");
        await QueryTests.AddAllAsync(partition, readings);
        double[] specials = [double.NaN, 1.0];
        Expression<Func<Reading, bool>>[] conditions =
        [
            x => x.Value == double.NaN, x => x.Value != double.NaN, x => x.Value < double.NaN, x => x.Value >= double.NaN, x => !(x.Value < double.NaN),
            x => x.Value < double.PositiveInfinity, x => x.Value > double.NegativeInfinity, x => x.Value == double.PositiveInfinity, x => x.Value != double.NegativeInfinity,
            x => x.Value <= double.MaxValue, x => x.Value > double.MaxValue, x => x.Value >= double.MinValue, x => x.Value == 0.0, x => x.Value == -0.0, x => x.Value < 0.0,
            x => x.Value > 0.0, x => x.Value == double.Epsilon, x => x.Value > 0.1, x => x.Value == 0.1,
            x => x.Maybe != double.NaN, x => x.Maybe == double.NaN, x => x.Maybe < double.PositiveInfinity, x => x.Maybe != double.PositiveInfinity, x => x.Maybe == 0.0, x => x.Maybe == null,
            x => specials.Contains(x.Value),
        ];

        foreach (var condition in conditions)
        {
            var query = partition.Query().Where(condition);
            await ExpectAsync(clientEvaluation ? query.Where(x => !x.Id.EndsWith("never")).AllowClientEvaluation() : query, readings.Where(condition.Compile()).Select(x => x.Id), $"Where({condition}){(clientEvaluation ? " with a condition only the library evaluates" : "")} on 0, -0, ε, -ε, 1, -1, double.MaxValue, double.MinValue, 0.1, 1e308; Maybe is null for every third");
        }
    }

    // Q-2, M-5, M-7, B-3: dates the service cannot store, in conditions

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "Q-2")]
    [Trait("Rule", "Q-4")]
    [Trait("Rule", "B-3")]
    public async Task Conditions_with_dates_before_1601_give_the_results_of_CSharp(bool indexes)
    {
        var host = Host(s => s.AddStore<When>(Table, b =>
        {
            b.Partition(x => x.Group).Key(x => x.Id);
            if (indexes)
            {
                b.Index(x => x.At).Index(x => x.Maybe).Index(x => x.Due, descending: true);
            }
        }));
        var earliest = new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        var latest = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        var records = new List<When>
        {
            new("g", "01", earliest, new DateTimeOffset(earliest), earliest, new DateTimeOffset(earliest)),
            new("g", "02", now, new DateTimeOffset(now), null, DateTimeOffset.MaxValue),
            new("g", "03", latest, DateTimeOffset.MaxValue, now, null),
        };
        await QueryTests.AddAllAsync(host.Store<When>().In("g"), records);
        if (!indexes)
        {
            // A row from before the library without these columns: they read as default (M-5), which is before 1601.
            await WriteRawAsync("g", "00");
            records.Insert(0, new When("g", "00", default, default, null, null));
        }

        var beforeEarliest = new DateTime(1600, 12, 31, 23, 59, 59, DateTimeKind.Utc);
        var earlyInBerlin = new DateTimeOffset(1601, 1, 1, 0, 30, 0, TimeSpan.FromHours(1));
        DateTime[] dates = [DateTime.MinValue, earliest];
        Expression<Func<When, bool>>[] conditions =
        [
            x => x.At == DateTime.MinValue, x => x.At == default, x => x.At != DateTime.MinValue, x => x.At > DateTime.MinValue, x => x.At >= DateTime.MinValue,
            x => x.At < new DateTime(1601, 1, 1), x => x.At <= beforeEarliest, x => x.At > beforeEarliest, x => x.At < DateTime.MaxValue, x => x.At == DateTime.MaxValue,
            x => dates.Contains(x.At),
            x => x.Due == DateTimeOffset.MinValue, x => x.Due < earlyInBerlin, x => x.Due > earlyInBerlin, x => x.Due != default, x => x.Due >= DateTimeOffset.MinValue,
            x => x.Maybe == DateTime.MinValue, x => x.Maybe != DateTime.MinValue, x => x.Maybe < new DateTime(1601, 1, 1), x => x.Maybe > DateTime.MinValue,
            x => x.MaybeDue == DateTimeOffset.MinValue, x => x.MaybeDue > DateTimeOffset.MinValue, x => x.MaybeDue < DateTimeOffset.MaxValue, x => x.MaybeDue <= earlyInBerlin,
        ];

        foreach (var condition in conditions)
        {
            await ExpectAsync(host.Store<When>().In("g").Query().Where(condition), records.Where(condition.Compile()).Select(x => x.Id), $"Where({condition}) {(indexes ? "with indexes on At, Maybe and Due" : "without indexes, with a row from before the library that lacks every date column")}");
        }
    }

    // Q-2, Q-4: decimals at their edges

    [StorageFact]
    [Trait("Rule", "Q-2")]
    [Trait("Rule", "Q-4")]
    public async Task Decimals_compare_as_numbers_to_the_last_digit()
    {
        decimal[] prices =
        [
            1m, 1.0m, 1.00m, 1.0000000000000000000000000001m, 0.9999999999999999999999999999m, decimal.MaxValue, decimal.MinValue,
            0.0000000000000000000000000001m, -0.0000000000000000000000000001m, 0m, 0.000m, 79228162514264337593543950334m, -1.5m, 100m, 1E2m,
        ];
        var priced = prices.Select((price, i) => new Priced("g", $"{i:D2}", price, i % 4 == 0 ? null : price)).ToArray();
        var partition = Host<Priced>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Priced>().In("g");
        await QueryTests.AddAllAsync(partition, priced);
        decimal[] some = [1m, 0m, 100.00m];
        Expression<Func<Priced, bool>>[] conditions =
        [
            x => x.Price == 1m, x => x.Price != 1m, x => x.Price > 1m, x => x.Price >= 1.000m, x => x.Price < 1m, x => x.Price == 1.0000000000000000000000000001m,
            x => x.Price == decimal.MaxValue, x => x.Price > 79228162514264337593543950334m, x => x.Price < -79228162514264337593543950334m, x => x.Price == 0m,
            x => x.Price > 0m, x => x.Price < 0m, x => x.Price == 100.0m, x => some.Contains(x.Price), x => x.Maybe == null, x => x.Maybe < 0.5m, x => x.Maybe == 1.000m,
            x => x.Maybe != 0m,
        ];

        foreach (var condition in conditions)
        {
            await ExpectAsync(partition.Query().Where(condition), priced.Where(condition.Compile()).Select(x => x.Id), $"Where({condition}) on 1, 1.0, 1.00, 1 + 1e-28, 1 - 1e-28, decimal.MaxValue, decimal.MinValue, ±1e-28, 0, 0.000, MaxValue - 1, -1.5, 100, 1E2");
        }
    }

    // Q-1, Q-2, K-2: text at the edges of UTF-16

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "Q-1")]
    [Trait("Rule", "Q-2")]
    public async Task Text_conditions_compare_ordinally_at_the_edges_of_UTF16(bool index)
    {
        string?[] texts = ["a", "a\uffff", "a\uffffb", "\uffff", "\uffff\uffff", "b", "a\ud800", "a\udbff\udfff", "a\ue000", "a\0", "a\0b", "", "\0", "a\ud800b", null, "a\ud83d\ude00"];
        var notes = texts.Select((text, i) => new Note("f", $"{i:D2}", text)).ToArray();
        var partition = Host<Note>(s =>
        {
            s.Partition(x => x.Folder).Key(x => x.Id);
            if (index)
            {
                s.Index(x => x.Text);
            }
        }).Store<Note>().In("f");
        await QueryTests.AddAllAsync(partition, notes);

        foreach (var text in new[] { "a\uffff", "\uffff", "a", "a\0", "\0", "a\ud800", "\ud800", "a\udbff", "a\ud83d", "" })
        {
            var what = $"'{Show(text)}' on {(index ? "an indexed" : "a")} property with texts {string.Join(", ", texts.Select(t => t is null ? "null" : $"'{Show(t)}'"))}";
            await ExpectAsync(partition.Query().Where(x => x.Text != null && x.Text.StartsWith(text, StringComparison.Ordinal)), notes.Where(x => x.Text?.StartsWith(text, StringComparison.Ordinal) == true).Select(x => x.Id), $"Text starts with {what}");
            await ExpectAsync(partition.Query().Where(x => string.CompareOrdinal(x.Text, text) > 0), notes.Where(x => string.CompareOrdinal(x.Text, text) > 0).Select(x => x.Id), $"Text > {what}");
            await ExpectAsync(partition.Query().Where(x => string.CompareOrdinal(x.Text, text) <= 0), notes.Where(x => string.CompareOrdinal(x.Text, text) <= 0).Select(x => x.Id), $"Text <= {what}");
            await ExpectAsync(partition.Query().Where(x => x.Text == text), notes.Where(x => x.Text == text).Select(x => x.Id), $"Text == {what}");
            await ExpectAsync(partition.Query().Where(x => x.Text != text), notes.Where(x => x.Text != text).Select(x => x.Id), $"Text != {what}");
        }
    }

    [StorageFact]
    [Trait("Rule", "Q-1")]
    [Trait("Rule", "Q-2")]
    [Trait("Rule", "K-2")]
    public async Task Key_conditions_compare_ordinally_at_the_edges_of_UTF16()
    {
        string[] keys = ["a", "a\uffff", "a\uffffb", "\uffff", "\uffff\uffff", "b", "a\ud800", "a\udbff\udfff", "a\ue000", "a\0", "a\0b", "\0", "a\ud800b", "a\ud83d\ude00", "a\ufffd"];
        var partition = Host<Note>(Note.Declare).Store<Note>().In("f");
        await QueryTests.AddAllAsync(partition, keys.Select(key => new Note("f", key)));

        foreach (var text in new[] { "a\uffff", "\uffff", "a", "a\0", "\0", "a\ud800", "\ud800", "a\udbff", "a\ud83d", "a\ufffd" })
        {
            var what = $"'{Show(text)}' (the order of such keys is not checked)";
            await ExpectAsync(partition.Query().Where(x => x.Id.StartsWith(text)), keys.Where(x => x.StartsWith(text, StringComparison.Ordinal)), $"Id starts with {what}", sets: true);
            await ExpectAsync(partition.Query().Where(x => string.CompareOrdinal(x.Id, text) > 0), keys.Where(x => string.CompareOrdinal(x, text) > 0), $"Id > {what}", sets: true);
            await ExpectAsync(partition.Query().Where(x => string.CompareOrdinal(x.Id, text) <= 0), keys.Where(x => string.CompareOrdinal(x, text) <= 0), $"Id <= {what}", sets: true);
            await ExpectAsync(partition.Query().Where(x => x.Id == text), keys.Where(x => x == text), $"Id == {what}", sets: true);
        }
    }

    // Q-2: enums by value, also without a name

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "Q-2")]
    [Trait("Rule", "Q-4")]
    [Trait("Rule", "M-3")]
    public async Task Enum_values_without_a_name_compare_by_value(bool indexes)
    {
        Status[] statuses = [(Status)0, (Status)42, (Status)(-1), Status.Open, Status.Closed, Status.Archived, (Status)4];
        Status?[] previous = [null, (Status)42, Status.Closed, (Status)0, (Status)(-7), Status.Archived, Status.Open];
        var items = statuses.Select((status, i) => new Item { Group = "g", Id = $"{i}", Status = status, Previous = previous[i] }).ToArray();
        var partition = Host(s => s.AddStore<Item>(Table, indexes ? Item.DeclareWithIndexes : Item.Declare)).Store<Item>().In("g");
        await QueryTests.AddAllAsync(partition, items);
        Check.Sequence(statuses, (await partition.Query().ToListAsync()).Select(x => x.Value.Status), "Every value of the enum survives, also those without a name (M-3).");
        Status[] some = [(Status)42, Status.Open, (Status)0];
        Expression<Func<Item, bool>>[] conditions =
        [
            x => x.Status == (Status)42, x => x.Status == 0, x => x.Status == (Status)(-1), x => x.Status != Status.Open, x => x.Status > Status.Closed,
            x => x.Status < Status.Open, x => x.Status >= Status.Archived, x => x.Status <= 0, x => some.Contains(x.Status),
            x => x.Previous == (Status)42, x => x.Previous > Status.Archived, x => x.Previous != 0, x => x.Previous == null, x => x.Previous < 0,
        ];

        foreach (var condition in conditions)
        {
            await ExpectAsync(partition.Query().Where(condition), items.Where(condition.Compile()).Select(x => x.Id), $"Where({condition}) on Status 0, 42, -1, Open (2), Closed (1), Archived (3), 4 and Previous null, 42, Closed, 0, -7, Archived, Open, {(indexes ? "with" : "without")} indexes");
        }
    }

    // Q-2, Q-4: the library evaluates a condition as the server does

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "Q-2")]
    [Trait("Rule", "Q-4")]
    public async Task Every_condition_gives_the_same_results_whether_the_server_or_the_library_evaluates_it(bool indexes)
    {
        // Or-ed with a condition only the library can evaluate, a condition can no longer go to the server: the library has
        // to evaluate it itself, and must come to the same results as the server (Q-2).
        var items = ItemConditions.Items(50, seed: 21);
        var partition = Host(s => s.AddStore<Item>(Table, indexes ? Item.DeclareWithIndexes : Item.Declare)).Store<Item>().In("g");
        await QueryTests.AddAllAsync(partition, items);

        foreach (var (text, expression, matches) in ItemConditions.All.Values)
        {
            var library = new Condition<Item>(text, expression, matches).Or(new("Id ends with never", x => x.Id.EndsWith("never"), _ => false));
            string[] expected = [.. items.Where(matches).Select(x => x.Id)];
            var because = $"Where({text}), {(indexes ? "with" : "without")} indexes";

            Check.Sequence(expected, (await partition.Query().Where(expression).ToListAsync()).Select(x => x.Value.Id), $"{because}, as the server evaluates it as far as it can.");
            Check.Sequence(expected, (await partition.Query().Where(library.Expression).AllowClientEvaluation().ToListAsync()).Select(x => x.Value.Id), $"{because} || Id ends with never, which only the library can evaluate.");
        }
    }

    // Q-9: full pages from many short ones

    [StorageFact]
    [Trait("Rule", "Q-9")]
    [Trait("Rule", "B-4")]
    public async Task Pages_of_1000_are_full_whatever_the_backend_returns_at_a_time()
    {
        var items = Enumerable.Range(0, 2100).Select(i => new Item { Group = "g", Id = $"{i:D4}", Name = i % 3 == 0 ? "skip" : "keep", Number = i }).ToArray();
        var store = Host<Item>(Item.DeclareWithIndexes).Store<Item>();
        await QueryTests.AddAllAsync(store.In("g"), items);
        string[] all = [.. items.Select(x => x.Id)];
        string[] kept = [.. items.Where(x => x.Name == "keep").Select(x => x.Id)];

        await ExpectPagesAsync(store.In("g").Query(), all, [1000, 1000, 100], "key order");
        await ExpectPagesAsync(store.In("g").Query().Where(x => x.Name == "keep"), kept, [1000, 400], "Name == keep, by the index");
        await ExpectPagesAsync(store.In("g").Query().Where(x => x.Name!.Contains("ee")).AllowClientEvaluation(), kept, [1000, 400], "Name contains ee, evaluated by the library");
        await ExpectPagesAsync(store.In("g").Query().Where(x => x.Number >= 1100), all[1100..], [1000], "Number >= 1100: exactly one full page, so no cursor");
        await ExpectPagesAsync(store.QueryAllPartitions().AllowScan(), all, [1000, 1000, 100], "all partitions");

        async Task ExpectPagesAsync(IStoreQuery<Item> query, string[] expected, int[] sizes, string what)
        {
            var (ids, counts) = (new List<string>(), new List<int>());
            string? cursor = null;
            do
            {
                var page = await query.PageAsync(1000, cursor);
                ids.AddRange(page.Items.Select(x => x.Value.Id));
                counts.Add(page.Items.Count);
                cursor = page.Cursor;
                Assert.True(counts.Count <= sizes.Length, $"{what}: more pages than expected: {string.Join(", ", counts)}");
            }
            while (cursor is not null);

            Check.Sequence(sizes, counts, $"{what}: sizes of the pages of 1,000; every page but the last is full, and the cursor is null exactly when nothing follows (Q-9).");
            Check.Sequence(expected, ids, $"{what}: all pages together.");
        }
    }

    // Q-9: a record that moves in the order while the pages are read

    [StorageFact]
    [Trait("Rule", "Q-9")]
    [Trait("Rule", "Q-12")]
    public async Task A_record_whose_order_value_changes_between_pages_comes_at_its_new_position_or_not_at_all()
    {
        var store = Host<Item>(Item.DeclareWithIndexes).Store<Item>();
        await QueryTests.AddAllAsync(store.In("g"), Enumerable.Range(1, 6).Select(i => new Item { Group = "g", Id = $"{i}", Number = i * 10 }));
        var query = store.In("g").Query().OrderBy(x => x.Number);

        var first = await query.PageAsync(2);
        Check.Sequence(["1", "2"], first.Items.Select(x => x.Value.Id), "The first page, by Number.");

        // Record 1 was returned and moves behind the cursor; record 6 was not and moves before it.
        await store.UpsertAsync(new Item { Group = "g", Id = "1", Number = 100 });
        await store.UpsertAsync(new Item { Group = "g", Id = "6", Number = 5 });
        var rest = new List<string>();
        for (var cursor = first.Cursor; cursor is not null;)
        {
            var page = await query.PageAsync(2, cursor);
            rest.AddRange(page.Items.Select(x => $"{x.Value.Id}:{x.Value.Number}"));
            cursor = page.Cursor;
        }

        Check.Sequence(["3:30", "4:40", "5:50", "1:100"], rest, "The pages after the changes: the records that did not change exactly once and in order; record 1 again at its new position, in its current state; record 6 not at all (Q-9).");
    }

    // B-3: conditions around 8,000 characters after URL encoding

    public static TheoryData<string, int> FilterUnits => new()
    {
        { "a", 1 }, { "ü", 6 }, { "😀", 12 }, { "'", 2 }, { "%", 3 }, { " ", 1 }, { "\ud800", 9 },
    };

    [StorageTheory, MemberData(nameof(FilterUnits))]
    [Trait("Rule", "B-3")]
    [Trait("Rule", "Q-13")]
    public async Task Conditions_around_8000_characters_after_URL_encoding_work(string unit, int encoded)
    {
        // The value of a condition is swept so that a filter with it goes from about 400 characters under the limit of
        // B-3 to about 100 over, at the least length any URL encoding can have (one character for 'a' and a space, three
        // per byte of UTF-8 otherwise, quotes doubled). Whatever the library adds to a filter, no query may be rejected.
        var partition = Host<Note>(s => s.Partition(x => x.Folder).Key(x => x.Id)).Store<Note>().In("f");
        string Text(int times) => string.Concat(Enumerable.Repeat(unit, times));
        var (from, to) = ((8000 - 400) / encoded, (8000 + 100) / encoded);
        Note[] notes = [new("f", "a", Text(from)), new("f", "b", Text((from + to) / 2)), new("f", "c", Text(to)), new("f", "d", "short"), new("f", "e")];
        await QueryTests.AddAllAsync(partition, notes);

        for (var times = from; times <= to; times += Math.Max(1, (to - from) / 40))
        {
            var text = Text(times);
            var what = $"a text of {times:N0} times '{Show(unit)}' (about {times * encoded:N0} characters after URL encoding)";
            await ExpectAsync(partition.Query().Where(x => x.Text == text), notes.Where(x => x.Text == text).Select(x => x.Id), $"Text == {what}");
            await ExpectAsync(partition.Query().Where(x => x.Text == text || x.Text == "short"), notes.Where(x => x.Text == text || x.Text == "short").Select(x => x.Id), $"Text == {what} || Text == short");
            await ExpectAsync(partition.Query().Where(x => string.CompareOrdinal(x.Text, text) >= 0), notes.Where(x => string.CompareOrdinal(x.Text, text) >= 0).Select(x => x.Id), $"Text >= {what}");
        }
    }

    private static async Task ExpectAsync<T>(IStoreQuery<T> query, IEnumerable<string> expectedIds, string because, bool sets = false) where T : class
    {
        string[] expected = [.. expectedIds];
        IReadOnlyList<Stored<T>>? result = null;

        var exception = await Check.Capture(async () => result = await query.ToListAsync());

        Assert.True(exception is null, $"{because}: the query threw {exception}");
        string[] actual = [.. result!.Select(x => Id(x.Value))];
        Check.Sequence<string>(sets ? [.. expected.Order(StringComparer.Ordinal)] : expected, sets ? [.. actual.Order(StringComparer.Ordinal)] : actual, $"{because}: ids of the matches{(sets ? "" : " in key order")}.");
        Check.Equal(expected.Length, await query.CountAsync(), $"{because}: CountAsync.");
    }

    private static string Id<T>(T value) => value switch
    {
        Item item => item.Id,
        Note note => note.Id,
        Reading reading => reading.Id,
        When moment => moment.Id,
        Priced priced => priced.Id,
        _ => throw new NotSupportedException(typeof(T).Name),
    };

    private static async Task<List<string>> PagesAsync(IStoreQuery<Item> query, int size)
    {
        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var page = await query.PageAsync(size, cursor);
            ids.AddRange(page.Items.Select(x => x.Value.Id));
            Assert.True(page.Cursor is null || page.Items.Count == size, $"A page that is not the last has {page.Items.Count} of {size} records.");
            Assert.True(ids.Count <= 10_000, "The cursors lead nowhere.");
            cursor = page.Cursor;
        }
        while (cursor is not null);

        return ids;
    }

    private static string Show(string text) => string.Concat(text.Select(c => char.IsControl(c) || char.IsSurrogate(c) || c > '\u007e' ? $"\\u{(int)c:x4}" : c.ToString()));

    public sealed record Reading(string Group, string Id, double Value, double? Maybe);

    public sealed record When(string Group, string Id, DateTime At, DateTimeOffset Due, DateTime? Maybe, DateTimeOffset? MaybeDue);

    public sealed record Priced(string Group, string Id, decimal Price, decimal? Maybe);
}

public sealed class QueryEdgeCaseTests_Fake() : QueryEdgeCaseTests(null);

public sealed class QueryEdgeCaseTests_FakeWithShortPages() : QueryEdgeCaseTests(FakePaging.ShortAndEmpty);
