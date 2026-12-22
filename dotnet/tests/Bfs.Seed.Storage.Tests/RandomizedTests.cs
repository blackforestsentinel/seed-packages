using Azure;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// Random writes and queries with fixed seeds, compared with a simple model in memory. A failure names the
/// seed, the step and what was done.
/// </summary>
[Trait("Area", "Randomized")]
public abstract class RandomizedTests(StorageEnvironment environment) : StorageTest(environment)
{
    private int Scale => Env is FakeEnvironment ? 1 : 4;

    [StorageTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [Trait("Rule", "I-1")]
    [Trait("Rule", "I-4")]
    [Trait("Rule", "I-10")]
    public async Task Random_writes_leave_what_the_model_says(int seed)
    {
        var random = new Random(seed);
        var hosts = new[] { Host<Member>(Member.Declare), Host<Member>(Member.Declare) };
        var model = new Dictionary<(string Team, string Id), Stored<Member>>();
        for (var step = 0; step < 200 / Scale; step++)
        {
            var store = hosts[random.Next(2)].Store<Member>();
            var member = RandomMember(random);
            var key = (member.Team, member.Id);
            var existing = model.GetValueOrDefault(key);
            var taken = model.Values.Any(m => (m.Value.Team, m.Value.Id) != key && Conflicts(m.Value, member));
            var operation = random.Next(6);
            var what = $"Seed {seed}, step {step}: {new[] { "AddAsync", "UpsertAsync", "ReplaceAsync", "ModifyAsync", "DeleteAsync", "unit of work" }[operation]} of {member}; before: {existing?.Value.ToString() ?? "no record"}";
            Stored<Member>? result = null;
            var exception = await Check.Capture(async () => result = operation switch
            {
                0 => await store.AddAsync(member),
                1 => await store.UpsertAsync(member),
                2 => await store.ReplaceAsync(member, existing?.ETag ?? ETag.All),
                3 => await store.In(member.Team).ModifyAsync(member.Id, _ => member),
                4 => await DeleteAsync(store, key),
                _ => await CommitAsync(store, member),
            });

            var expected = operation switch
            {
                0 when existing is not null => typeof(DuplicateKeyException),
                2 when existing is null && !taken => typeof(ConcurrencyException),
                3 when existing is null => null,
                4 => null,
                _ when taken => typeof(UniqueConstraintException),
                _ => null,
            };

            // A replace of a missing record with a taken value has two reasons to fail; which one wins is not specified.
            var eitherWay = operation == 2 && existing is null && taken;
            Assert.True(eitherWay ? exception is ConcurrencyException or UniqueConstraintException : exception?.GetType() == expected,
                $"{what}. Expected: {expected?.Name ?? "success"}. Actual: {exception?.ToString() ?? "success"}");
            if (exception is null && operation == 4)
            {
                model.Remove(key);
            }
            else if (exception is null && result is not null)
            {
                model[key] = result;
            }

            if (step % 40 == 39)
            {
                await CheckModelAsync(hosts[0], model, what);
            }
        }

        await CheckModelAsync(hosts[1], model, $"Seed {seed}, at the end");

        static bool Conflicts(Member a, Member b) =>
            (a.Passport is not null && a.Passport == b.Passport)
            || (a.Team == b.Team && ((a.Badge is not null && a.Badge == b.Badge) || (!string.IsNullOrWhiteSpace(a.Email) && a.Email.Trim().Equals(b.Email?.Trim(), StringComparison.OrdinalIgnoreCase))));

        static async Task<Stored<Member>?> DeleteAsync(IStore<Member> store, (string Team, string Id) key)
        {
            await store.In(key.Team).DeleteAsync(key.Id);
            return null;
        }

        static async Task<Stored<Member>?> CommitAsync(IStore<Member> store, Member member)
        {
            await store.In(member.Team).BeginUnitOfWork().Upsert(member).CommitAsync();
            return await store.In(member.Team).GetAsync(member.Id);
        }
    }

    [StorageTheory]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [Trait("Rule", "I-1")]
    [Trait("Rule", "I-8")]
    [Trait("Rule", "W-5")]
    public async Task Concurrent_random_writes_keep_records_and_indexes_consistent(int seed)
    {
        // Four instances write to the same 16 records at once; values of all three unique indexes are scarce.
        var hosts = Enumerable.Range(0, 4).Select(_ => Host<Member>(Member.Declare)).ToArray();
        var steps = 40 / Scale;
        var done = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await Task.WhenAll(hosts.Select((host, writer) => Task.Run(async () =>
        {
            var random = new Random((seed * 100) + writer);
            var store = host.Store<Member>();
            for (var step = 0; step < steps; step++)
            {
                var member = RandomMember(random);
                var partition = store.In(member.Team);
                var neighbour = $"m{(int.Parse(member.Id[1..], System.Globalization.CultureInfo.InvariantCulture) + 1) % 8}";
                var operation = random.Next(7);
                var name = new[] { "AddAsync", "UpsertAsync", "ReplaceAsync with ETag.All", "ModifyAsync", "DeleteAsync", "unit of work that upserts it and deletes its neighbour", "unit of work that adds it" }[operation];
                var exception = await Check.Capture(async () =>
                {
                    switch (operation)
                    {
                        case 0:
                            await store.AddAsync(member);
                            break;
                        case 1:
                            await store.UpsertAsync(member);
                            break;
                        case 2:
                            await store.ReplaceAsync(member, ETag.All);
                            break;
                        case 3:
                            await partition.ModifyAsync(member.Id, _ => member);
                            break;
                        case 4:
                            await partition.DeleteAsync(member.Id);
                            break;
                        case 5:
                            await partition.BeginUnitOfWork().Upsert(member).Delete<Member>(neighbour).CommitAsync();
                            break;
                        default:
                            await partition.BeginUnitOfWork().Add(member).CommitAsync();
                            break;
                    }
                });

                done.Enqueue($"instance {writer}, step {step}: {name} of {member} -> {exception?.GetType().Name ?? "success"}");
                Assert.True(exception is null or StorageConflictException, $"Seed {seed}, instance {writer} of 4 that write at once, step {step}: {name} of {member}. Only success or a conflict (DuplicateKeyException, ConcurrencyException, UniqueConstraintException) is an outcome, but: {exception}");
            }
        })));

        var what = $"Seed {seed}: after four instances wrote at once, {steps} writes each (the last: {string.Join("; ", done.TakeLast(6))})";
        var all = await hosts[0].Store<Member>().QueryAllPartitions().AllowScan().ToListAsync();
        Check.Sequence([], all.Where(m => m.Value.Passport is not null).GroupBy(m => m.Value.Passport).Where(g => g.Count() > 1).Select(g => $"{g.Key}: {string.Join(" and ", g.Select(m => $"{m.Value.Team}/{m.Value.Id}"))}"), $"{what}: passports that several records have, although they are unique in the table.");
        Check.Sequence([], all.Where(m => m.Value.Badge is not null).GroupBy(m => (m.Value.Team, m.Value.Badge)).Where(g => g.Count() > 1).Select(g => $"{g.Key}: {string.Join(" and ", g.Select(m => m.Value.Id))}"), $"{what}: badges that several records of a partition have.");
        Check.Sequence([], all.Where(m => !string.IsNullOrWhiteSpace(m.Value.Email)).GroupBy(m => (m.Value.Team, m.Value.Email!.Trim().ToLowerInvariant())).Where(g => g.Count() > 1).Select(g => $"{g.Key}: {string.Join(" and ", g.Select(m => m.Value.Id))}"), $"{what}: emails that several records of a partition have after normalize.");
        await MemberIndexes.AssertConsistentAsync(hosts[1], what, exactRows: false);

        // Claims that a race left behind time out, so in the end every value can be used again.
        Time.Advance(TimeSpan.FromHours(1));
        foreach (var member in all)
        {
            await hosts[2].Store<Member>().In(member.Value.Team).DeleteAsync(member.Value.Id);
        }

        for (var i = 1; i <= 5; i++)
        {
            await hosts[3].Store<Member>().AddAsync(new Member("v", $"n{i}") { Passport = $"P{i}", Badge = $"{i}" });
        }

        await MemberIndexes.AssertConsistentAsync(hosts[3], $"{what}, all records were deleted an hour later and every passport was given to a new record", exactRows: false);
    }

    [StorageTheory]
    [InlineData(10, false)]
    [InlineData(11, false)]
    [InlineData(12, true)]
    [InlineData(13, true)]
    [InlineData(14, true)]
    [Trait("Rule", "Q-1")]
    [Trait("Rule", "Q-2")]
    [Trait("Rule", "Q-5")]
    [Trait("Rule", "Q-9")]
    [Trait("Rule", "N-3")]
    public async Task Random_queries_give_what_LINQ_gives(int seed, bool indexes)
    {
        var random = new Random(seed);
        var partition = Host<Item>(store =>
        {
            (indexes ? (Action<StoreBuilder<Item>>)Item.DeclareWithIndexes : Item.Declare)(store);
            store.TrackAdded();
        }).Store<Item>().In("g");
        var items = ItemConditions.Items(80 / Scale, seed);
        await QueryTests.AddAllAsync(partition, items);

        // Random changes, so that the indexes have a history.
        var created = items.Select(x => x.Id).ToList();
        for (var i = 0; i < items.Length; i++)
        {
            if (i % 7 == 3)
            {
                await partition.DeleteAsync(items[i].Id);
                await partition.BeginUnitOfWork().Add(items[i]).CommitAsync();
                created.Remove(items[i].Id);
                created.Add(items[i].Id);
            }

            if (random.Next(2) == 0)
            {
                items[i] = ItemConditions.Items(1, (seed * 1000) + i)[0] with { Id = items[i].Id };
                await partition.BeginUnitOfWork().Upsert(items[i]).CommitAsync();
            }
        }

        Condition<Item>[] atoms = [.. ItemConditions.All.Values];
        for (var round = 0; round < 150 / Scale; round++)
        {
            var condition = RandomCondition(depth: random.Next(4));
            var (query, expected) = (partition.Query().Where(condition.Expression), items.Where(condition.Matches));
            var order = "key";
            switch (indexes ? random.Next(5) : random.Next(2) * 4)
            {
                case 4:
                    (query, expected, order) = (query.NewestFirst(), expected.OrderByDescending(x => created.IndexOf(x.Id)), "creation, newest first");
                    break;
                case 1:
                    (query, expected, order) = (query.OrderBy(x => x.Number), expected.OrderBy(x => x.Number), "Number");
                    break;
                case 2:
                    (query, expected, order) = (query.OrderByDescending(x => x.Score), expected.OrderBy(x => x.Score is null).ThenByDescending(x => x.Score), "Score, descending");
                    break;
                case 3:
                    (query, expected, order) = (query.OrderBy(x => x.Finished), expected.OrderBy(x => x.Finished is null).ThenBy(x => x.Finished), "Finished");
                    break;
            }

            Item[] all = [.. expected];
            var what = $"Seed {seed}, round {round}: {condition.Text}, ordered by {order}, {(indexes ? "with" : "without")} indexes";
            Check.Sequence(all.Select(x => x.Id), (await query.ToListAsync()).Select(x => x.Value.Id), what);
            if (round % 3 == 0)
            {
                var size = random.Next(1, 20);
                var paged = new List<string>();
                string? cursor = null;
                do
                {
                    var page = await query.PageAsync(size, cursor);
                    paged.AddRange(page.Items.Select(x => x.Value.Id));
                    cursor = page.Cursor;
                    Assert.True(paged.Count <= all.Length, $"{what}: pages of {size} give more records than there are.");
                }
                while (cursor is not null);

                Check.Sequence(all.Select(x => x.Id), paged, $"{what}, in pages of {size}");
            }
        }

        Condition<Item> RandomCondition(int depth)
        {
            var condition = depth == 0 ? atoms[random.Next(atoms.Length)]
                : random.Next(2) == 0 ? RandomCondition(depth - 1).And(RandomCondition(depth - 1))
                : RandomCondition(depth - 1).Or(RandomCondition(depth - 1));
            return random.Next(4) == 0 ? condition.Not() : condition;
        }
    }

    private static Member RandomMember(Random random) => new(random.Next(3) == 0 ? "u" : "t", $"m{random.Next(8)}")
    {
        City = Pick(random, null, "", "Ulm", "Bonn", "Aue"),
        Score = random.Next(3) == 0 ? null : random.Next(-2, 3),
        Email = Pick(random, null, null, " ", "a@x", "A@x ", "b@x", "c@x", "d@x"),
        Badge = Pick(random, null, null, "1", "2", "3", "4", "5"),
        Passport = Pick(random, null, null, "P1", "P2", "P3", "P4", "P5"),
        Visits = random.Next(100),
    };

    private static T Pick<T>(Random random, params T[] values) => values[random.Next(values.Length)];

    private static async Task CheckModelAsync(TestHost host, Dictionary<(string Team, string Id), Stored<Member>> model, string what)
    {
        Check.Sequence(
            model.Values.OrderBy(m => m.Value.Team, StringComparer.Ordinal).ThenBy(m => m.Value.Id, StringComparer.Ordinal),
            await host.Store<Member>().QueryAllPartitions().AllowScan().ToListAsync(),
            $"{what}: all records with values and ETags.");
        await MemberIndexes.AssertConsistentAsync(host, what);
    }
}

public sealed class RandomizedTests_Fake() : RandomizedTests(new FakeEnvironment());

public sealed class RandomizedTests_FakeWithShortPages() : RandomizedTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class RandomizedTests_Azurite() : RandomizedTests(new AzuriteEnvironment());
