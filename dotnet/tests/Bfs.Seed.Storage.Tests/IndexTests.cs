using Azure;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC I: index rows and unique values.</summary>
[Trait("Area", "Indexes")]
public abstract class IndexTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static readonly Dictionary<string, Func<string, string?, Member>> WithUnique = new()
    {
        ["Badge"] = (id, value) => new Member("t", id) { Badge = value },
        ["Email"] = (id, value) => new Member("t", id) { Email = value },
        ["Passport"] = (id, value) => new Member("t", id) { Passport = value },
    };

    [StorageFact]
    [Trait("Rule", "I-1")]
    public async Task Indexes_agree_with_the_records_after_every_kind_of_write()
    {
        var host = Host<Member>(Member.Declare);
        var store = host.Store<Member>();
        var partition = store.In("t");
        Task CheckAsync(string after, params string[] free) => MemberIndexes.AssertConsistentAsync(host, $"After {after}", exactRows: true, free);

        var a = await store.AddAsync(new Member("t", "a") { City = "Ulm", Score = 5, Email = "A@x", Badge = "1", Passport = "P1" });
        await store.AddAsync(new Member("t", "b") { City = "Ulm" });
        await store.AddAsync(new Member("u", "a") { City = "Ulm", Score = 5, Email = "a@X", Badge = "1", Passport = "P2" });
        await CheckAsync("AddAsync");
        a = await store.ReplaceAsync(a.Value with { City = "Bonn", Score = -5, Email = "c@x", Badge = "2", Passport = "P3" }, a.ETag);
        await CheckAsync("ReplaceAsync of all values", "a-x", "P1");
        a = await store.ReplaceAsync(a.Value with { Visits = 1 }, a.ETag);
        await CheckAsync("ReplaceAsync of a property without an index");
        await store.UpsertAsync(new Member("t", "a") { City = null, Score = null, Badge = "3" });
        await CheckAsync("UpsertAsync that removes values", "2", "c@x", "P3");
        await store.UpsertAsync(new Member("t", "c") { City = "Aue", Score = 0, Passport = "P3" });
        await CheckAsync("UpsertAsync of a new record");
        await partition.ModifyAsync("c", m => m with { City = "Ulm", Score = int.MaxValue, Email = "a@x", Passport = null });
        await CheckAsync("ModifyAsync", "P3");
        await partition.BeginUnitOfWork().Delete<Member>("a").Upsert(new Member("t", "b") { City = "Kiel", Badge = "3" }).Add(new Member("t", "d") { Passport = "P3" }).CommitAsync();
        await CheckAsync("a unit of work");
        await partition.DeleteAsync("c");
        await CheckAsync("DeleteAsync", "a-x");
    }

    [StorageFact]
    [Trait("Rule", "I-1")]
    public async Task Indexes_agree_with_the_records_after_failed_writes()
    {
        var host = Host<Member>(Member.Declare);
        var store = host.Store<Member>();
        var old = await store.AddAsync(new Member("t", "a") { City = "Ulm", Badge = "1", Passport = "P1" });
        var a = await store.ReplaceAsync(old.Value with { Score = 1 }, old.ETag);
        await store.AddAsync(new Member("t", "b") { City = "Ulm", Badge = "2", Passport = "P2" });
        foreach (var (what, write) in new (string, Func<Task>)[]
        {
            ("a duplicate add", () => store.AddAsync(new Member("t", "a") { City = "Bonn", Badge = "9", Passport = "P9" })),
            ("a stale replace", () => store.ReplaceAsync(old.Value with { City = "Bonn", Badge = "9", Passport = "P9" }, old.ETag)),
            ("a replace of a missing record", () => store.ReplaceAsync(new Member("t", "z") { City = "Bonn", Badge = "9", Passport = "P9" }, ETag.All)),
            ("a stale delete", () => store.In("t").DeleteAsync("a", old.ETag)),
            ("a taken badge", () => store.ReplaceAsync(a.Value with { City = "Bonn", Badge = "2", Passport = "P9" }, a.ETag)),
            ("a taken passport", () => store.ReplaceAsync(a.Value with { City = "Bonn", Badge = "9", Passport = "P2" }, a.ETag)),
        })
        {
            await Check.ThrowsAsync<StorageConflictException>(write, $"{what} must be a conflict.");
            await MemberIndexes.AssertConsistentAsync(host, $"After {what}", exactRows: true, "9", "P9");
        }
    }

    [StorageFact]
    [Trait("Rule", "I-2")]
    public async Task A_plain_index_covers_records_with_null()
    {
        var partition = Host<Member>(Member.Declare).Store<Member>().In("t");
        await partition.BeginUnitOfWork()
            .Add(new Member("t", "1")).Add(new Member("t", "2") { City = "b" }).Add(new Member("t", "3") { City = "" }).Add(new Member("t", "4")).Add(new Member("t", "5") { City = "a" })
            .CommitAsync();

        Check.Sequence(["3", "5", "2", "1", "4"], (await partition.Query().OrderBy(x => x.City).ToListAsync()).Select(m => m.Value.Id), "Order by City: \"\" , a, b, then the nulls.");
        Check.Sequence(["1", "4"], (await partition.Query().Where(x => x.City == null).ToListAsync()).Select(m => m.Value.Id), "City == null.");
        Check.Sequence(["3"], (await partition.Query().Where(x => x.City == "").ToListAsync()).Select(m => m.Value.Id), "City == \"\", which is not null.");
    }

    [StorageFact]
    [Trait("Rule", "I-2")]
    [Trait("Rule", "K-2")]
    public async Task Every_permitted_key_works_with_every_index_also_the_longest()
    {
        // The service allows keys of 1,024 characters, Azurite only 512, and the rows of an index may need some more than the key.
        var real = Env is FakeEnvironment;
        var length = real ? 1024 : 300;
        var host = Host<Member>(s =>
        {
            Member.Declare(s);
            s.TrackAdded(acrossPartitions: true);
        });
        var store = host.Store<Member>();
        var partition = store.In("t");
        var stem = new string('k', length - 1);
        string[] keys = [stem + "1", stem + "2", "a|b", "a", "~a", "a/b", "a%2Fb", " a", "ü😀", "a\nb", "a#b?c\\d", "A"];
        var added = new List<Stored<Member>>();
        for (var i = 0; i < keys.Length; i++)
        {
            // The second long key also gets the longest values there are.
            var longest = real && i == 1;
            var member = new Member("t", keys[i]) { City = longest ? new string('c', 300) : "Ulm", Score = 5, Email = $" M{i}@x ", Badge = longest ? new string('b', 256) : $"b{i}", Passport = longest ? new string('p', 256) : $"p{i}" };
            var exception = await Check.Capture(async () => added.Add(await store.AddAsync(member)));
            Assert.True(exception is null, $"Adding a record with {Describe(keys[i])} to a store with an index of every kind, also unique in the table and newest first across partitions{(longest ? ", and with values of 256 characters in the unique indexes" : "")}: {exception}");
            Time.Advance(TimeSpan.FromSeconds(1));
        }

        string Describe(string key) => key.Length > 50 ? $"a key of {key.Length} letters ending in {key[^1]}" : $"the key '{key.Replace("\n", "\\n")}'";
        async Task AssertAllAsync(string because)
        {
            var expected = added.OrderBy(x => x.Value.Id, StringComparer.Ordinal).ToArray();
            Stored<Member>[] Sorted(IEnumerable<Stored<Member>> found) => [.. found.OrderBy(x => x.Value.Id, StringComparer.Ordinal)];
            Check.Sequence(expected, Sorted(await partition.Query().ToListAsync()), $"{because}: all records of the partition.");
            Check.Sequence(expected.Where(x => x.Value.City == "Ulm"), Sorted(await partition.Query().Where(x => x.City == "Ulm").ToListAsync()), $"{because}: City == Ulm, by the index.");
            Check.Sequence(expected, Sorted(await partition.Query().OrderByDescending(x => x.Score).ToListAsync()), $"{because}: all records by the descending index Score.");
            Check.Sequence(added.AsEnumerable().Reverse(), (await partition.LatestAsync(100)).Items, $"{because}: LatestAsync of the partition, newest first.");
            Check.Sequence(added.AsEnumerable().Reverse(), (await store.LatestAsync(100)).Items, $"{because}: LatestAsync of the store, newest first.");
            foreach (var member in added)
            {
                var what = $"{because}: the record with {Describe(member.Value.Id)}";
                Check.Equal(member, await partition.GetAsync(member.Value.Id), $"{what}, by GetAsync.");
                Check.Equal(member, await partition.FindByUniqueAsync("Email", member.Value.Email!.ToUpperInvariant()), $"{what}, by the unique index Email.");
                Check.Equal(member, await partition.FindByUniqueAsync("Badge", member.Value.Badge!), $"{what}, by the unique index Badge.");
                Check.Equal(member, await store.FindByUniqueAsync("Passport", member.Value.Passport!), $"{what}, by the global unique index Passport.");
            }
        }

        await AssertAllAsync("After adding");

        // Changes to one of the two long keys must not touch the other.
        added[0] = (await partition.ModifyAsync(keys[0], m => m with { City = "Bonn", Score = 1, Badge = "new", Passport = "new" }))!;
        added[2] = await store.ReplaceAsync(added[2].Value with { City = "Bonn" }, added[2].ETag);
        await AssertAllAsync("After changing the first long key and 'a|b'");
        Check.Sequence(new[] { keys[0], keys[2] }.Order(StringComparer.Ordinal), (await partition.Query().Where(x => x.City == "Bonn").ToListAsync()).Select(x => x.Value.Id).Order(StringComparer.Ordinal), "City == Bonn after the change.");

        Check.Equal(true, await partition.DeleteAsync(keys[1]), "DeleteAsync of the second long key.");
        var deleted = added[1];
        added.RemoveAt(1);
        await AssertAllAsync("After deleting the second long key");
        Check.Null(await partition.FindByUniqueAsync("Badge", deleted.Value.Badge!), "The badge of the deleted record is free.");
        Check.Null(await store.FindByUniqueAsync("Passport", deleted.Value.Passport!), "The passport of the deleted record is free.");
        await store.AddAsync(deleted.Value with { Id = "new" });
    }

    [StorageFact]
    [Trait("Rule", "I-3")]
    public async Task Every_key_type_and_its_nullable_form_can_be_indexed()
    {
        await IndexesAsync(["-", "A", "a", "b", "ba"], "");
        await IndexesAsync<int>([int.MinValue, -10, -9, 0, 9, 10, int.MaxValue]);
        await IndexesAsync<int?>([int.MinValue, -10, -9, 0, 9, 10, int.MaxValue]);
        await IndexesAsync<long?>([long.MinValue, -10L, 0L, 10L, long.MaxValue]);
        await IndexesAsync<bool>([false, true]);
        await IndexesAsync<bool?>([false, true]);
        await IndexesAsync<DateOnly?>([DateOnly.MinValue, new DateOnly(2026, 1, 1), DateOnly.MaxValue]);
        await IndexesAsync<DateTimeOffset?>([new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero), Start, Start.AddTicks(1), DateTimeOffset.MaxValue]);
        await IndexesAsync<DateTime?>([new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc), Start.UtcDateTime, Start.UtcDateTime.AddTicks(1)]);

        async Task IndexesAsync<T>(T[] inOrder, params T[] first)
        {
            var name = $"{typeof(T)}";
            var partition = Host<MappingTests.Cell<T>>(s => s.SinglePartition($"p{name.GetHashCode()}").Key(x => x.Id)
                .Index(x => x.Value, name: "Up").Index(x => x.Value, descending: true, name: "Down").UniqueIndex(x => x.Value, name: "Unique")).Store<MappingTests.Cell<T>>().In($"p{name.GetHashCode()}");
            T[] all = [.. first, .. inOrder];
            var unit = partition.BeginUnitOfWork();
            for (var i = all.Length - 1; i >= 0; i--)
            {
                unit.Add(new MappingTests.Cell<T>("g", $"{i}") { Value = all[i] });
            }

            await unit.CommitAsync();

            Check.Sequence(all, (await partition.Query().OrderBy(x => x.Value).ToListAsync()).Select(x => x.Value.Value), $"Ascending index on {name}.");
            Check.Sequence(all.Reverse(), (await partition.Query().OrderByDescending(x => x.Value).ToListAsync()).Select(x => x.Value.Value), $"Descending index on {name}.");
            foreach (var value in all)
            {
                Check.Equal(value, (await partition.FindByUniqueAsync("Unique", value!))!.Value.Value, $"Unique index on {name}.");
            }
        }
    }

    [StorageFact]
    [Trait("Rule", "I-3")]
    public async Task Guids_and_enums_can_be_indexed()
    {
        var store = Host<Item>(s => s.Partition(x => x.Group).Key(x => x.Id).UniqueIndex(x => x.Reference).Index(x => x.Status).Index(x => x.Previous)).Store<Item>();
        var partition = store.In("g");
        Guid[] guids = [.. Enumerable.Range(1, 5).Select(i => new Guid(i, 0, 0, new byte[8]))];
        Status?[] statuses = [Status.Open, null, Status.Closed, Status.Open, Status.Archived];
        for (var i = 0; i < 5; i++)
        {
            await store.AddAsync(new Item { Group = "g", Id = $"{i}", Reference = guids[i], Previous = statuses[i], Status = statuses[i] ?? Status.Closed });
        }

        Check.Equal("3", (await partition.FindByUniqueAsync("Reference", guids[3]))?.Value.Id, "Unique index on a Guid.");
        Check.Sequence(["1", "2"], (await partition.Query().Where(x => x.Status == Status.Closed).ToListAsync()).Select(x => x.Value.Id), "Index on an enum, Status == Closed.");
        Check.Sequence(["0", "3"], (await partition.Query().Where(x => x.Previous == Status.Open).ToListAsync()).Select(x => x.Value.Id), "Index on a nullable enum, Previous == Open.");
        Check.Sequence(["4", "1", "2", "0", "3"], (await partition.Query().OrderBy(x => x.Status).ToListAsync()).Select(x => x.Value.Id), "OrderBy on the index of an enum: by name (Archived, Closed, Open), not by number, as key parts order (I-2, K-4); ties in key order.");
        Check.Sequence(["4", "2", "0", "3", "1"], (await partition.Query().OrderBy(x => x.Previous).ToListAsync()).Select(x => x.Value.Id), "OrderBy on the index of a nullable enum: by name, nulls last.");
    }

    [StorageTheory]
    [InlineData("Badge")]
    [InlineData("Email")]
    [InlineData("Passport")]
    [Trait("Rule", "I-3")]
    public async Task A_unique_value_may_have_256_characters_but_not_more(string index)
    {
        var host = Host<Member>(Member.Declare);
        var store = host.Store<Member>();
        var longest = new string('x', 255);

        await store.AddAsync(WithUnique[index]("a", longest + "1"));
        await store.AddAsync(WithUnique[index]("b", longest + "2"));
        await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(WithUnique[index]("c", longest + "12")), $"A value of 257 characters in the unique index {index}.");

        Check.Equal("b", (await store.In("t").FindByUniqueAsync(index, longest + "2"))?.Value.Id, "Values of 256 characters that differ in the last one are different.");
        await MemberIndexes.AssertConsistentAsync(host, "After unique values of 256 characters");
    }

    [StorageFact]
    [Trait("Rule", "I-3")]
    public async Task The_length_of_a_unique_value_counts_after_normalize()
    {
        var store = Host<Member>(Member.Declare).Store<Member>();
        var padded = new string(' ', 300) + "a@x";

        await store.AddAsync(new Member("t", "a") { Email = padded });

        Check.Equal(padded, (await store.In("t").FindByUniqueAsync("Email", "A@X"))?.Value.Email, "303 characters are 3 after normalize (trim, lower case); the record keeps the original.");
    }

    [StorageFact]
    [Trait("Rule", "I-3")]
    public async Task A_plain_index_takes_long_text()
    {
        var host = Host<Member>(Member.Declare);
        var partition = host.Store<Member>().In("t");

        // Azurite takes keys of 512 characters only, the service 1,024 (B-3). An index that keeps all it can of a value
        // is right, so there the texts are just a little longer than a unique index would take.
        var real = Env is FakeEnvironment;
        var prefix = new string('x', real ? 5000 : 270);
        string[] cities = [prefix + "a", prefix + "b", prefix, new string('x', 257), new string('x', 256), .. real ? [new string('ü', 300), new string('ü', 301)] : Array.Empty<string>()];
        for (var i = 0; i < cities.Length; i++)
        {
            await host.Store<Member>().AddAsync(new Member("t", $"{i}") { City = cities[i] });
        }

        for (var i = 0; i < cities.Length; i++)
        {
            var city = cities[i];
            Check.Sequence([$"{i}"], (await partition.Query().Where(x => x.City == city).ToListAsync()).Select(m => m.Value.Id), $"City == a text of {city.Length} characters; others start the same.");
        }

        Check.Sequence(["0", "1", "2", "3", "4"], (await partition.Query().Where(x => x.City!.StartsWith("xxx")).ToListAsync()).Select(m => m.Value.Id), "City starts with xxx.");
        Check.Sequence(["0", "1"], (await partition.Query().Where(x => string.Compare(x.City, prefix) > 0 && string.Compare(x.City, "y") < 0).ToListAsync()).Select(m => m.Value.Id), $"City greater than the common text of {prefix.Length} characters and less than y.");
    }

    [StorageFact]
    [Trait("Rule", "I-4")]
    public async Task A_unique_value_holds_per_partition()
    {
        var store = Host<Member>(Member.Declare).Store<Member>();
        await store.AddAsync(new Member("t", "a") { Badge = "1" });

        var exception = await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Member("t", "b") { Badge = "1" }), "Badge 1 is taken in partition t.");
        Check.Equal(("Badge", Table, "t", "b"), (exception.IndexName, exception.Table, exception.PartitionKey, exception.RowKey), "Index, table and key of the record being written in the exception.");
        Check.Null(await store.In("t").GetAsync("b"), "The record must not be written.");

        await store.AddAsync(new Member("u", "b") { Badge = "1" });
        Check.Equal("b", (await store.In("u").FindByUniqueAsync("Badge", "1"))?.Value.Id, "Another partition is independent.");
    }

    [StorageFact]
    [Trait("Rule", "I-4")]
    public async Task Every_way_to_write_checks_unique_values()
    {
        var store = Host<Member>(Member.Declare).Store<Member>();
        await store.AddAsync(new Member("t", "a") { Badge = "1", Email = "a@x", Passport = "P" });
        var b = await store.AddAsync(new Member("t", "b"));
        foreach (var (index, taken) in new[] { ("Badge", b.Value with { Badge = "1" }), ("Email", b.Value with { Email = " A@X" }), ("Passport", b.Value with { Passport = "P" }) })
        {
            foreach (var (how, write) in new (string, Func<Task>)[]
            {
                ("AddAsync", () => store.AddAsync(taken with { Id = "c" })),
                ("ReplaceAsync", () => store.ReplaceAsync(taken, b.ETag)),
                ("ReplaceAsync with ETag.All", () => store.ReplaceAsync(taken, ETag.All)),
                ("UpsertAsync", () => store.UpsertAsync(taken)),
                ("UpsertAsync of a new record", () => store.UpsertAsync(taken with { Id = "c" })),
                ("ModifyAsync", () => store.In("t").ModifyAsync("b", _ => taken)),
                ("a unit of work", () => store.In("t").BeginUnitOfWork().Upsert(taken).CommitAsync()),
            })
            {
                var exception = await Check.ThrowsAsync<UniqueConstraintException>(write, $"{how} with a taken {index}.");
                Check.Equal(index, exception.IndexName, $"Index in the exception of {how}.");
            }
        }

        Check.Equal(b, await store.In("t").GetAsync("b"), "The record is unchanged.");
        Check.Equal(2, await store.In("t").Query().CountAsync(), "No record was added.");
    }

    [StorageTheory]
    [InlineData("Badge")]
    [InlineData("Email")]
    [InlineData("Passport")]
    [Trait("Rule", "I-4")]
    public async Task Null_is_exempt_and_writing_the_same_value_back_is_no_conflict(string index)
    {
        var host = Host<Member>(Member.Declare);
        var store = host.Store<Member>();
        await store.AddAsync(WithUnique[index]("null1", null));
        await store.AddAsync(WithUnique[index]("null2", null));
        var a = await store.AddAsync(WithUnique[index]("a", "v"));

        a = await store.ReplaceAsync(a.Value with { Visits = 1 }, a.ETag);
        await store.UpsertAsync(a.Value with { Visits = 2 });
        await store.In("t").ModifyAsync("a", m => m with { Visits = 3 });
        await store.In("t").BeginUnitOfWork().Upsert(a.Value with { Visits = 4 }).CommitAsync();

        Check.Equal(4, (await store.In("t").FindByUniqueAsync(index, "v"))?.Value.Visits, "The record still has its value.");
        await MemberIndexes.AssertConsistentAsync(host, $"After writing the same {index} back");
    }

    [StorageTheory]
    [InlineData("Badge")]
    [InlineData("Passport")]
    [Trait("Rule", "I-3")]
    public async Task Empty_and_whitespace_text_are_values_of_a_unique_index_without_normalize(string index)
    {
        var store = Host<Member>(Member.Declare).Store<Member>();
        await store.AddAsync(WithUnique[index]("empty", ""));
        await store.AddAsync(WithUnique[index]("space", " "));

        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(WithUnique[index]("x", "")), $"The empty text is taken in index {index}; only null is exempt.");
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(WithUnique[index]("x", " ")), $"A space is taken in index {index}.");
        Check.Equal("empty", (await store.In("t").FindByUniqueAsync(index, ""))?.Value.Id, "Find by the empty text.");
        Check.Equal("space", (await store.In("t").FindByUniqueAsync(index, " "))?.Value.Id, "Find by a space.");
    }

    [StorageFact]
    [Trait("Rule", "I-4")]
    public async Task Unique_values_are_compared_exactly()
    {
        string[] values = ["a", "A", "a/b", "a%2Fb", "a|b", "~", "ä", "ä", "😀", "1", "01", "a ", "#", "?", "a'b"];
        var store = Host<Member>(Member.Declare).Store<Member>();
        for (var i = 0; i < values.Length; i++)
        {
            var exception = await Check.Capture(() => store.AddAsync(new Member("t", $"{i}") { Badge = values[i], Passport = values[i] }));
            Check.Null(exception, $"'{values[i]}' is different from all values before it: {string.Join(" ", values[..i])}");
        }

        for (var i = 0; i < values.Length; i++)
        {
            Check.Equal($"{i}", (await store.In("t").FindByUniqueAsync("Badge", values[i]))?.Value.Id, $"Record with the badge '{values[i]}'.");
            Check.Equal($"{i}", (await store.FindByUniqueAsync("Passport", values[i]))?.Value.Id, $"Record with the passport '{values[i]}'.");
        }
    }

    [StorageFact]
    [Trait("Rule", "I-5")]
    public async Task Normalized_values_are_compared_and_originals_kept()
    {
        var store = Host<Member>(Member.Declare).Store<Member>();
        var added = await store.AddAsync(new Member("t", "a") { Email = " Ada@Example.com" });

        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Member("t", "b") { Email = "ada@EXAMPLE.com " }), "The addresses are the same after normalize.");
        Check.Equal(added, await store.In("t").FindByUniqueAsync("Email", "ADA@example.com"), "FindByUniqueAsync normalizes its input; the record keeps the original.");
        Check.Equal(1, await store.In("t").Query().Where(x => x.Email == " Ada@Example.com").CountAsync(), "Conditions compare the original.");
        Check.Equal(0, await store.In("t").Query().Where(x => x.Email == "ada@example.com").CountAsync(), "Conditions do not normalize.");
    }

    [StorageTheory]
    [InlineData(IndexScope.Partition)]
    [InlineData(IndexScope.Global)]
    [Trait("Rule", "I-5")]
    public async Task Normalize_to_null_or_whitespace_counts_as_null(IndexScope scope)
    {
        var store = Host<Member>(s => Member.DeclareWithoutIndexes(s).UniqueIndex(x => x.Email, scope, v => v == "none" ? null : v.Trim())).Store<Member>();

        await store.AddAsync(new Member("t", "1") { Email = "none" });
        await store.AddAsync(new Member("t", "2") { Email = "none" });
        await store.AddAsync(new Member("t", "3") { Email = "  " });
        await store.AddAsync(new Member("t", "4") { Email = "" });

        Check.Null(await store.In("t").FindByUniqueAsync("Email", "none"), "normalize returns null for the input, so nothing is found.");
        Check.Null(await store.In("t").FindByUniqueAsync("Email", " "), "normalize returns an empty text for the input, so nothing is found.");
        Check.Equal(4, await store.In("t").Query().CountAsync(), "All four records are stored.");
    }

    [StorageFact]
    [Trait("Rule", "I-6")]
    public async Task FindByUnique_checks_index_and_value()
    {
        var store = Host<Member>(Member.Declare).Store<Member>();
        await store.AddAsync(new Member("t", "a") { Badge = "1", Passport = "P" });
        var partition = store.In("t");

        Check.Null(await partition.FindByUniqueAsync("Badge", "2"), "No match in the partition.");
        Check.Null(await store.FindByUniqueAsync("Passport", "Q"), "No match in the store.");
        await Check.ThrowsAsync<ArgumentException>(() => partition.FindByUniqueAsync("Nope", "1"), "Unknown index on the partition.");
        await Check.ThrowsAsync<ArgumentException>(() => store.FindByUniqueAsync("Nope", "1"), "Unknown index on the store.");
        await Check.ThrowsAsync<ArgumentException>(() => partition.FindByUniqueAsync("City", "Ulm"), "City is not a unique index.");
        await Check.ThrowsAsync<ArgumentException>(() => store.FindByUniqueAsync("Badge", "1"), "Badge is unique per partition; the store finds by global indexes only.");
        await Check.ThrowsAsync<ArgumentException>(() => partition.FindByUniqueAsync("Badge", null!), "A null value on the partition.");
        await Check.ThrowsAsync<ArgumentException>(() => store.FindByUniqueAsync("Passport", null!), "A null value on the store.");
        await Check.ThrowsAsync<ArgumentException>(() => partition.FindByUniqueAsync("Badge", 1), "An int for a string index on the partition.");
        await Check.ThrowsAsync<ArgumentException>(() => store.FindByUniqueAsync("Passport", Guid.Empty), "A Guid for a string index on the store.");
    }

    [StorageFact]
    [Trait("Rule", "I-6")]
    public async Task FindByUnique_of_a_partition_finds_global_values_of_this_partition_only()
    {
        var store = Host<Member>(Member.Declare).Store<Member>();
        var added = await store.AddAsync(new Member("t", "a") { Passport = "P" });

        Check.Equal(added, await store.FindByUniqueAsync("Passport", "P"), "The store finds it in any partition.");
        Check.Equal(added, await store.In("t").FindByUniqueAsync("Passport", "P"), "Its own partition finds it.");
        Check.Null(await store.In("u").FindByUniqueAsync("Passport", "P"), "Another partition does not.");
    }

    [StorageTheory]
    [InlineData("Badge")]
    [InlineData("Email")]
    [InlineData("Passport")]
    [Trait("Rule", "I-7")]
    public async Task A_taken_key_wins_over_a_taken_unique_value(string index)
    {
        var host = Host<Member>(Member.Declare);
        var store = host.Store<Member>();
        await store.AddAsync(WithUnique[index]("a", "1"));
        await store.AddAsync(WithUnique[index]("b", "2"));

        await Check.ThrowsAsync<DuplicateKeyException>(() => store.AddAsync(WithUnique[index]("a", "1")), $"The same record again: key and {index} are taken.");
        await Check.ThrowsAsync<DuplicateKeyException>(() => store.AddAsync(WithUnique[index]("a", "2")), $"The key is taken by one record, the {index} by another.");
        await Check.ThrowsAsync<DuplicateKeyException>(() => store.In("t").BeginUnitOfWork().Add(WithUnique[index]("a", "2")).CommitAsync(), "The same in a unit of work.");
        await MemberIndexes.AssertConsistentAsync(host, $"After adds with a taken key and a taken {index}");
    }

    [StorageTheory]
    [InlineData("Badge", "t")]
    [InlineData("Passport", "t")]
    [InlineData("Passport", "u")]
    [Trait("Rule", "I-8")]
    public async Task Of_two_concurrent_adds_of_a_unique_value_exactly_one_succeeds(string index, string secondTeam)
    {
        var (one, two) = (Host<Member>(Member.Declare), Host<Member>(Member.Declare));
        for (var round = 0; round < 15; round++)
        {
            var value = $"v{round}";
            var results = await Task.WhenAll(
                Check.Capture(() => one.Store<Member>().AddAsync(WithUnique[index]($"one{round}", value))),
                Check.Capture(() => two.Store<Member>().AddAsync(WithUnique[index]($"two{round}", value) with { Team = secondTeam })));

            Check.Equal(1, results.Count(r => r is null), $"Number of successful adds in round {round}. Exceptions: {string.Join(" / ", results.Select(r => r?.Message ?? "none"))}");
            Check.Equal(1, results.OfType<UniqueConstraintException>().Count(), $"The other add fails with UniqueConstraintException. Exceptions: {string.Join(" / ", results.Select(r => r?.ToString() ?? "none"))}");
        }

        await MemberIndexes.AssertConsistentAsync(one, $"After concurrent adds of the same {index}");
    }

    [StorageTheory]
    [InlineData("Badge")]
    [InlineData("Email")]
    [InlineData("Passport")]
    [Trait("Rule", "I-9")]
    public async Task Changing_a_value_or_deleting_the_record_frees_it(string index)
    {
        var host = Host<Member>(Member.Declare);
        var store = host.Store<Member>();
        var a = await store.AddAsync(WithUnique[index]("a", "1"));
        a = await store.ReplaceAsync(WithUnique[index]("a", "2"), a.ETag);
        await store.AddAsync(WithUnique[index]("b", "1"));
        await store.In("t").ModifyAsync("a", _ => WithUnique[index]("a", "3"));
        await store.AddAsync(WithUnique[index]("c", "2"));
        await store.UpsertAsync(WithUnique[index]("a", null));
        await store.AddAsync(WithUnique[index]("d", "3"));
        await store.In("t").DeleteAsync("b");
        await store.AddAsync(WithUnique[index]("e", "1"));

        Check.Sequence(["e", "c", "d"], [(await store.In("t").FindByUniqueAsync(index, "1"))?.Value.Id, (await store.In("t").FindByUniqueAsync(index, "2"))?.Value.Id, (await store.In("t").FindByUniqueAsync(index, "3"))?.Value.Id], "Owners of the values 1, 2 and 3.");
        await MemberIndexes.AssertConsistentAsync(host, $"After freeing and reusing values of {index}");
    }

    [StorageFact]
    [Trait("Rule", "I-10")]
    public async Task A_global_value_is_unique_across_partitions()
    {
        var store = Host<Member>(Member.Declare).Store<Member>();
        await store.AddAsync(new Member("t", "a") { Passport = "P" });

        var exception = await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Member("u", "b") { Passport = "P" }), "Passport P is taken in another partition.");

        Check.Equal(("Passport", Table, "u", "b"), (exception.IndexName, exception.Table, exception.PartitionKey, exception.RowKey), "Index, table and key of the record being written in the exception.");
        Check.Null(await store.In("u").GetAsync("b"), "The record must not be written.");
    }

    [StorageFact]
    [Trait("Rule", "I-10")]
    [Trait("Rule", "I-12")]
    public async Task Records_with_the_same_key_in_two_partitions_do_not_share_a_global_value()
    {
        var host = Host<Member>(Member.Declare);
        var store = host.Store<Member>();
        var first = await store.AddAsync(new Member("t", "a") { Passport = "P" });

        var exception = await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Member("u", "a") { Passport = "P" }), "Record t/a has passport P; record u/a has the same key in another partition, but it is another record.");
        Check.Equal(("Passport", "u", "a"), (exception.IndexName, exception.PartitionKey, exception.RowKey), "Index and key of the record being written in the exception.");
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.UpsertAsync(new Member("u", "a") { Passport = "P" }), "The same with UpsertAsync.");
        var other = await store.AddAsync(new Member("u", "a") { Passport = "Q" });
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.In("u").ModifyAsync("a", m => m with { Passport = "P" }), "The same with ModifyAsync of the existing record u/a.");

        Check.Equal(first, await store.FindByUniqueAsync("Passport", "P"), "Owner of P.");
        Check.Null(await store.In("u").FindByUniqueAsync("Passport", "P"), "Partition u has no record with P.");
        Check.Equal(true, await store.In("u").DeleteAsync("a"), "DeleteAsync of u/a.");
        Check.Equal(first, await store.FindByUniqueAsync("Passport", "P"), "Deleting u/a must not free the value of t/a.");
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Member("v", "b") { Passport = "P" }), "P still belongs to t/a.");
        await store.AddAsync(new Member("v", "a") { Passport = other.Value.Passport });
        await MemberIndexes.AssertConsistentAsync(host, "After writes to records with the same key in three partitions");
    }

    [StorageFact]
    [Trait("Rule", "I-4")]
    public async Task An_index_can_have_a_name_of_its_own()
    {
        var store = Host<Member>(s => Member.DeclareWithoutIndexes(s).UniqueIndex(x => x.Badge, name: "ByBadge").UniqueIndex(x => x.Passport, IndexScope.Global, name: "ByPassport")).Store<Member>();
        await store.AddAsync(new Member("t", "a") { Badge = "1", Passport = "P" });

        var exception = await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Member("t", "b") { Badge = "1" }), "The badge is taken.");

        Check.Equal("ByBadge", exception.IndexName, "IndexName is the declared name.");
        Check.Equal("a", (await store.In("t").FindByUniqueAsync("ByBadge", "1"))?.Value.Id, "Find by the declared name.");
        Check.Equal("a", (await store.FindByUniqueAsync("ByPassport", "P"))?.Value.Id, "Find by the declared name of the global index.");
        await Check.ThrowsAsync<ArgumentException>(() => store.In("t").FindByUniqueAsync("Badge", "1"), "The property name is no index name here.");
    }
}

public sealed class IndexTests_Fake() : IndexTests(new FakeEnvironment());

public sealed class IndexTests_FakeWithShortPages() : IndexTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class IndexTests_Azurite() : IndexTests(new AzuriteEnvironment());
