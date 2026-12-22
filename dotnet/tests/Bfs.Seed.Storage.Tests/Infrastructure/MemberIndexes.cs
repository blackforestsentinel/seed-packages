using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// The reusable check for SPEC I-1: what the indexes of <see cref="Member"/> answer must be what a full read of
/// the records says, and the table must hold exactly the index rows a freshly written one has.
/// </summary>
public static class MemberIndexes
{
    /// <param name="host">Reads through this instance; use one without pending faults.</param>
    /// <param name="because">What happened before, for the failure message.</param>
    /// <param name="exactRows">
    /// False if claims of global values may be left over: after a crash, a failed release or a race (I-11, I-14).
    /// The rows of the partitions of the records are compared in any case: index rows change in the batch of
    /// their record (I-1), so none can be missing or left over there.
    /// </param>
    /// <param name="free">Values that no record has any more.</param>
    public static async Task AssertConsistentAsync(TestHost host, string because, bool exactRows = true, params string[] free)
    {
        var store = host.Store<Member>();
        var everything = await store.QueryAllPartitions().AllowScan().ToListAsync();
        foreach (var team in everything.GroupBy(m => m.Value.Team))
        {
            var partition = store.In(team.Key);
            var all = await partition.Query().ToListAsync();
            Check.Sequence(team, all, $"{because}: a partition query and a table scan must return the same records.");
            await CheckIndexesAsync(partition, [.. all], because);
            foreach (var value in free)
            {
                foreach (var index in new[] { nameof(Member.Email), nameof(Member.Badge), nameof(Member.Passport) })
                {
                    Check.Null(await partition.FindByUniqueAsync(index, value), $"{because}: no record has '{value}', so index {index} must not find one.");
                }
            }
        }

        var actual = await CountRowsAsync(host.Backend, store.TableName);
        var expected = await CountRowsOfFreshTableAsync(everything.Select(m => m.Value));
        Check.Equal(expected.Ordinary, actual.Ordinary, $"{because}: number of rows in the partitions of the records (records and their index rows), compared with a fresh table with the same {everything.Count} record(s). More: orphaned index rows; fewer: missing ones.");
        if (exactRows)
        {
            Check.Equal(expected.Reserved, actual.Reserved, $"{because}: number of rows in reserved partitions (claims of global values), compared with a fresh table with the same {everything.Count} record(s). More: claims that were not released; fewer: missing ones.");
        }
    }

    private static async Task CheckIndexesAsync(IPartition<Member> partition, Stored<Member>[] all, string because)
    {
        Check.Sequence(
            all.OrderBy(m => m.Value.City is null).ThenBy(m => m.Value.City, StringComparer.Ordinal),
            await partition.Query().OrderBy(x => x.City).ToListAsync(),
            $"{because}: ordering by index City must return all records with current values and ETags, nulls last.");
        Check.Sequence(
            all.OrderBy(m => m.Value.Score is null).ThenByDescending(m => m.Value.Score),
            await partition.Query().OrderByDescending(x => x.Score).ToListAsync(),
            $"{because}: ordering by index Score (descending) must return all records, nulls last.");
        foreach (var city in all.Select(m => m.Value.City).Distinct())
        {
            Check.Sequence(all.Where(m => m.Value.City == city), await partition.Query().Where(x => x.City == city).ToListAsync(), $"{because}: records with City == {city ?? "null"}.");
        }

        foreach (var score in all.Select(m => m.Value.Score).Distinct())
        {
            Check.Sequence(all.Where(m => m.Value.Score == score), await partition.Query().Where(x => x.Score == score).ToListAsync(), $"{because}: records with Score == {score?.ToString() ?? "null"}.");
        }

        foreach (var member in all)
        {
            if (!string.IsNullOrWhiteSpace(member.Value.Email))
            {
                Check.Equal(member, await partition.FindByUniqueAsync("Email", member.Value.Email), $"{because}: unique index Email must find the record with '{member.Value.Email}'.");
            }

            if (member.Value.Badge is { } badge)
            {
                Check.Equal(member, await partition.FindByUniqueAsync("Badge", badge), $"{because}: unique index Badge must find the record with '{badge}'.");
                Check.Sequence([member], await partition.Query().Where(x => x.Badge == badge).ToListAsync(), $"{because}: records with Badge == {badge}.");
            }

            if (member.Value.Passport is { } passport)
            {
                Check.Equal(member, await partition.FindByUniqueAsync("Passport", passport), $"{because}: global unique index Passport must find the record with '{passport}'.");
            }
        }
    }

    private static async Task<(int Ordinary, int Reserved)> CountRowsOfFreshTableAsync(IEnumerable<Member> members)
    {
        var environment = new FakeEnvironment();
        await using var host = new TestHost(environment, new FakeTimeProvider(), s => s.AddStore<Member>(environment.Table, Member.Declare), null);
        foreach (var member in members)
        {
            await host.Store<Member>().AddAsync(member);
        }

        return await CountRowsAsync(host.Backend, environment.Table);
    }

    /// <summary>Rows in partitions of records, and in those reserved for the library (PartitionKey starting with ~).</summary>
    private static async Task<(int Ordinary, int Reserved)> CountRowsAsync(IStorageBackend backend, string table)
    {
        var (ordinary, reserved) = (0, 0);
        string? continuation = null;
        do
        {
            var page = await backend.QueryRowsAsync(table, null, 1000, continuation);
            reserved += page.Rows.Count(r => r.PartitionKey.StartsWith('~'));
            ordinary += page.Rows.Count(r => !r.PartitionKey.StartsWith('~'));
            continuation = page.Continuation;
        }
        while (continuation is not null);
        return (ordinary, reserved);
    }
}
