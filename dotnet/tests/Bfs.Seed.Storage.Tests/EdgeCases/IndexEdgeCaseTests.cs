namespace Bfs.Seed.Storage.Tests.EdgeCases;

/// <summary>SPEC I: unique values at their limit, equal instants, and the order of long values.</summary>
[Trait("Area", "Indexes")]
[Trait("Category", "EdgeCase")]
public abstract class IndexEdgeCaseTests(FakePaging? paging) : FakeStorageTest(paging)
{
    /// <summary>Units of a unique value of 256 characters: escaped in keys, URLs and JSON, multibyte, half a pair.</summary>
    public static TheoryData<string> Units => ["%", "/", "\\", "#", "?", "|", "~", "'", "\0", "ü", "😀", "\ud800", "%2F"];

    [StorageTheory, MemberData(nameof(Units))]
    [Trait("Rule", "I-3")]
    [Trait("Rule", "I-4")]
    [Trait("Rule", "K-2")]
    public async Task A_unique_value_of_256_characters_of_any_text_works_in_both_scopes(string unit)
    {
        var value = string.Concat(Enumerable.Repeat(unit, 256 / unit.Length)).PadRight(256, 'x');
        var store = Host<Member>(Member.Declare).Store<Member>();
        var longKey = new string('k', 1024);
        var what = $"a value of 256 characters of '{Show(unit)}'";

        var first = await store.AddAsync(new Member("t", longKey) { Badge = value, Passport = value });

        Check.Equal(first, await store.In("t").FindByUniqueAsync("Badge", value), $"FindByUniqueAsync of {what} in the index of scope Partition, for a record with a key of 1,024 characters.");
        Check.Equal(first, await store.FindByUniqueAsync("Passport", value), $"FindByUniqueAsync of {what} in the global index.");
        var partition = await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Member("t", "b") { Badge = value }), $"A second record with {what} in the index of scope Partition (I-4).");
        Check.Equal("Badge", partition.IndexName, "IndexName of the exception.");
        var global = await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Member("u", "b") { Passport = value }), $"A record of another partition with {what} in the global index (I-4, I-10).");
        Check.Equal("Passport", global.IndexName, "IndexName of the exception.");
        await store.AddAsync(new Member("t", "c") { Badge = value[..255] + "y", Passport = value[..255] + "y" });
        Check.Equal("c", (await store.FindByUniqueAsync("Passport", value[..255] + "y"))?.Value.Id, $"A value that differs from {what} in the last character only is another value.");
    }

    [StorageFact]
    [Trait("Rule", "I-3")]
    public async Task The_limit_of_256_characters_counts_after_a_normalize_that_lengthens()
    {
        var store = Host<Member>(s => s.Partition(x => x.Team).Key(x => x.Id)
            .UniqueIndex(x => x.Badge, normalize: s => s + s)
            .UniqueIndex(x => x.Passport, IndexScope.Global, normalize: s => s + s)).Store<Member>();

        await store.AddAsync(new Member("t", "a") { Badge = new string('b', 128), Passport = new string('p', 128) });

        await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Member("t", "b") { Badge = new string('b', 129) }), "129 characters are 258 after normalize, too long for a unique index of scope Partition (I-3).");
        await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Member("t", "c") { Passport = new string('p', 129) }), "129 characters are 258 after normalize, too long for a global unique index (I-3).");
        Check.Equal("a", (await store.FindByUniqueAsync("Passport", new string('p', 128)))?.Value.Id, "128 characters are 256 after normalize, which is allowed.");
        Check.Equal(1, await store.QueryAllPartitions().AllowScan().CountAsync(), "Only the first record was written.");
    }

    // I-4 with values that are equal in C# but written differently

    [StorageFact]
    [Trait("Rule", "I-4")]
    [Trait("Rule", "I-6")]
    [Trait("Rule", "M-3")]
    public async Task The_same_instant_at_another_offset_is_the_same_unique_value()
    {
        var store = Host<Slot>(s => s.Partition(x => x.Room).Key(x => x.Id)
            .UniqueIndex(x => x.Starts, name: "Local")
            .UniqueIndex(x => x.Ends, IndexScope.Global, name: "Global")
            .Index(x => x.Starts, name: "Plain")).Store<Slot>();
        var noon = new DateTimeOffset(2026, 5, 4, 12, 0, 0, TimeSpan.Zero);
        var sameInBerlin = noon.ToOffset(TimeSpan.FromHours(2));

        var added = await store.AddAsync(new Slot("r", "a", noon, noon));

        Check.Equal(added, await store.In("r").FindByUniqueAsync("Local", sameInBerlin), "FindByUniqueAsync with 14:00+02:00, the same instant as 12:00 UTC.");
        Check.Equal(added, await store.FindByUniqueAsync("Global", sameInBerlin), "FindByUniqueAsync of the global index with 14:00+02:00.");
        Check.Sequence([added], await store.In("r").Query().Where(x => x.Starts == sameInBerlin).ToListAsync(), "Where(Starts == 14:00+02:00).");
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Slot("r", "b", sameInBerlin, null)), "A second record with 14:00+02:00, the value of the first (I-4).");
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Slot("s", "b", null, sameInBerlin)), "A record of another partition with 14:00+02:00 in the global index.");
    }

    [StorageFact]
    [Trait("Rule", "I-4")]
    [Trait("Rule", "M-3")]
    public async Task An_unspecified_DateTime_is_the_same_unique_value_as_UTC()
    {
        var store = Host<Shift>(s => s.Partition(x => x.Team).Key(x => x.Id).UniqueIndex(x => x.Begins).UniqueIndex(x => x.Closes, IndexScope.Global)).Store<Shift>();
        var utc = new DateTime(2026, 5, 4, 6, 0, 0, DateTimeKind.Utc);
        var unspecified = DateTime.SpecifyKind(utc, DateTimeKind.Unspecified);

        await store.AddAsync(new Shift("t", "a", unspecified, unspecified));

        Check.Equal("a", (await store.In("t").FindByUniqueAsync("Begins", utc))?.Value.Id, "06:00 of kind Unspecified is taken as UTC (M-3), so 06:00 UTC finds it.");
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Shift("t", "b", utc, null)), "06:00 UTC is the value of the first record (I-4).");
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Shift("u", "b", null, utc)), "06:00 UTC is the value of the first record in the global index.");
    }

    [StorageTheory]
    [InlineData("Replace")]
    [InlineData("Upsert")]
    [InlineData("Modify")]
    [InlineData("UnitOfWork")]
    [Trait("Rule", "I-4")]
    [Trait("Rule", "I-5")]
    [Trait("Rule", "I-9")]
    [Trait("Rule", "I-10")]
    public async Task Rewriting_a_value_in_another_form_keeps_it_taken(string write)
    {
        // The record changes from one form of each value to another that compares equal: the same normalized text, the
        // same instant. That is writing the same value back (I-4); the old value is not freed by the change (I-9), since
        // the record still has it.
        var store = Host<Badge>(s => s.Partition(x => x.Team).Key(x => x.Id)
            .UniqueIndex(x => x.Code, normalize: s => s.Trim().ToLowerInvariant(), name: "Local")
            .UniqueIndex(x => x.Global, IndexScope.Global, normalize: s => s.Trim().ToLowerInvariant(), name: "Global")
            .UniqueIndex(x => x.Since, IndexScope.Global, name: "Since")).Store<Badge>();
        var noon = new DateTimeOffset(2026, 5, 4, 12, 0, 0, TimeSpan.Zero);
        var added = await store.AddAsync(new Badge("t", "a", "Ab", "Cd", noon));
        var changed = added.Value with { Code = " aB ", Global = "CD ", Since = noon.ToOffset(TimeSpan.FromHours(-3)) };

        var exception = await Check.Capture(() => write switch
        {
            "Replace" => store.ReplaceAsync(changed, added.ETag),
            "Upsert" => store.UpsertAsync(changed),
            "Modify" => store.In("t").ModifyAsync("a", _ => changed),
            _ => store.In("t").BeginUnitOfWork().Upsert(changed).CommitAsync(),
        });

        Assert.True(exception is null, $"{write} of the record with its own values in another form is no conflict (I-4): {exception}");
        Check.Equal(changed, (await store.In("t").GetAsync("a"))?.Value, $"{write}: the record keeps the original forms (I-5).");
        Check.Equal("a", (await store.In("t").FindByUniqueAsync("Local", "AB"))?.Value.Id, $"After {write}: FindByUniqueAsync of the local value.");
        Check.Equal("a", (await store.FindByUniqueAsync("Global", "cd"))?.Value.Id, $"After {write}: FindByUniqueAsync of the global value.");
        Check.Equal("a", (await store.FindByUniqueAsync("Since", noon))?.Value.Id, $"After {write}: FindByUniqueAsync of the instant.");
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Badge("t", "b", "ab", null, null)), $"After {write}: the local value is still taken.");
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Badge("u", "b", null, "cd", null)), $"After {write}: the global value is still taken in another partition.");
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Badge("u", "c", null, null, noon)), $"After {write}: the instant is still taken in another partition.");
    }

    // I-2: values order as key parts do, also long ones that an index may shorten

    [StorageFact]
    [Trait("Rule", "I-2")]
    [Trait("Rule", "I-3")]
    [Trait("Rule", "Q-5")]
    [Trait("Rule", "Q-9")]
    public async Task Long_values_with_a_common_beginning_order_correctly_by_a_plain_index()
    {
        // A non-unique index may store a prefix (I-3), but the order must still be that of the values (I-2, K-4): these
        // consist of the characters of K-3, so they order ordinally, nulls last, ties in key order (Q-5).
        var common = new string('x', 1500);
        string?[] cities = [common + "b", common + "a", common, common + "a", null, "", common + "-", common + "ab", common[..300], "y", common + "a0", common + "A", "x", common + "_", null];
        var store = Host<Member>(s => s.Partition(x => x.Team).Key(x => x.Id).Index(x => x.City).Index(x => x.City, descending: true, name: "CityDown")).Store<Member>();
        var members = cities.Select((city, i) => new Member("t", $"{i:D2}") { City = city }).ToArray();
        await QueryTests.AddAllAsync(store.In("t"), members);
        string[] ascending = [.. members.OrderBy(m => m.City is null).ThenBy(m => m.City, StringComparer.Ordinal).Select(m => m.Id)];
        string[] descending = [.. members.OrderBy(m => m.City is null).ThenByDescending(m => m.City, StringComparer.Ordinal).Select(m => m.Id)];
        string[] greater = [.. members.Where(m => string.CompareOrdinal(m.City, common + "a") > 0).OrderBy(m => m.City, StringComparer.Ordinal).Select(m => m.Id)];

        await ExpectAsync(store.In("t").Query().OrderBy(x => x.City), ascending, "OrderBy(City)");
        await ExpectAsync(store.In("t").Query().OrderByDescending(x => x.City), descending, "OrderByDescending(City)");
        await ExpectAsync(store.In("t").Query().Where(x => string.Compare(x.City, common + "a") > 0).OrderBy(x => x.City), greater, "City > 1,500 x and a, OrderBy(City)");

        async Task ExpectAsync(IStoreQuery<Member> query, string[] expected, string what)
        {
            var because = $"{what} on texts of up to 1,502 characters, most of which begin with the same 1,500";
            Check.Sequence(expected, (await query.ToListAsync()).Select(m => m.Value.Id), $"{because}: ids in order; nulls last, ties in key order.");
            foreach (var size in new[] { 1, 2 })
            {
                var paged = new List<string>();
                string? cursor = null;
                do
                {
                    var page = await query.PageAsync(size, cursor);
                    paged.AddRange(page.Items.Select(m => m.Value.Id));
                    cursor = page.Cursor;
                    Assert.True(paged.Count <= expected.Length, $"{because}: pages of {size} give more records than there are: {string.Join(", ", paged)}");
                }
                while (cursor is not null);

                Check.Sequence(expected, paged, $"{because}, in pages of {size}.");
            }
        }
    }

    [StorageFact]
    [Trait("Rule", "I-2")]
    [Trait("Rule", "K-4")]
    public async Task Dates_at_any_offset_order_by_their_instant_in_an_index()
    {
        var store = Host<Slot>(s => s.Partition(x => x.Room).Key(x => x.Id).Index(x => x.Starts).Index(x => x.Ends, descending: true)).Store<Slot>();
        DateTimeOffset?[] dates =
        [
            new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.FromHours(5)),
            new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero),
            null,
            new DateTimeOffset(2026, 2, 28, 22, 15, 0, TimeSpan.FromHours(-9)),
            new DateTimeOffset(2026, 3, 1, 9, 30, 0, TimeSpan.FromHours(2)),
            new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.FromHours(-14)),
            DateTimeOffset.MaxValue,
        ];
        var slots = dates.Select((date, i) => new Slot("r", $"{i}", date, date)).ToArray();
        await QueryTests.AddAllAsync(store.In("r"), slots);

        // 07:00, 07:15, 07:30 and 08:00 UTC on 2026-03-01, 1601-01-01 14:00 UTC, the latest date, then null.
        Check.Sequence(["5", "0", "3", "4", "1", "6", "2"], (await store.In("r").Query().OrderBy(x => x.Starts).ToListAsync()).Select(x => x.Value.Id), "OrderBy(Starts) on dates given at offsets from -14 to +5 hours: by instant, nulls last.");
        Check.Sequence(["6", "1", "4", "3", "0", "5", "2"], (await store.In("r").Query().OrderByDescending(x => x.Ends).ToListAsync()).Select(x => x.Value.Id), "OrderByDescending(Ends): by instant, nulls last.");
        var twenty = new DateTimeOffset(2026, 3, 1, 9, 20, 0, TimeSpan.FromHours(2));
        Check.Sequence(["0", "3"], (await store.In("r").Query().Where(x => x.Starts < twenty).Where(x => x.Starts > new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)).ToListAsync()).Select(x => x.Value.Id), "A range of the index from 2000 to 07:20 UTC, given at +02:00: 07:00 and 07:15 UTC, in key order.");
    }

    private static string Show(string text) => string.Concat(text.Select(c => char.IsControl(c) || char.IsSurrogate(c) || c > '\u007e' ? $"\\u{(int)c:x4}" : c.ToString()));

    public sealed record Slot(string Room, string Id, DateTimeOffset? Starts, DateTimeOffset? Ends);

    public sealed record Badge(string Team, string Id, string? Code, string? Global, DateTimeOffset? Since);

    public sealed record Shift(string Team, string Id, DateTime? Begins, DateTime? Closes);
}

public sealed class IndexEdgeCaseTests_Fake() : IndexEdgeCaseTests(null);

public sealed class IndexEdgeCaseTests_FakeWithShortPages() : IndexEdgeCaseTests(FakePaging.ShortAndEmpty);
