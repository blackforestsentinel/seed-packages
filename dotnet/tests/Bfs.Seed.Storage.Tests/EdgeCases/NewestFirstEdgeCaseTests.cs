namespace Bfs.Seed.Storage.Tests.EdgeCases;

/// <summary>SPEC N: the largest page, and more records than fit into it, while the clock stands still.</summary>
[Trait("Area", "Newest first")]
[Trait("Category", "EdgeCase")]
public abstract class NewestFirstEdgeCaseTests(FakePaging? paging) : FakeStorageTest(paging)
{
    [StorageFact]
    [Trait("Rule", "N-2")]
    [Trait("Rule", "N-4")]
    [Trait("Rule", "Q-9")]
    public async Task One_more_record_than_the_largest_page_comes_on_a_page_of_its_own()
    {
        var host = Host<Post>(Post.DeclareAcross);
        var store = host.Store<Post>();
        string[] names = [.. Enumerable.Range(0, 1001).Select(i => $"{(i * 389) % 1001:D4}"), "b/x", "b/y"];
        foreach (var chunk in names.Take(1001).Chunk(50))
        {
            await QueryTests.AddAllAsync(store.In("a"), chunk.Select(id => new Post("a", id)));
        }

        foreach (var name in names.Skip(1001))
        {
            await store.AddAsync(new Post("b", name[2..]));
        }

        string[] partition = [.. names.Take(1001).Reverse()];
        string[] table = [.. names.Skip(1001).Select(n => n[2..]).Reverse(), .. partition];
        var because = "1,001 records in partition a and then 2 in b, all at the same time on the clock";

        foreach (var (what, expected, latest) in new (string, string[], Func<int, string?, Task<Page<Post>>>)[]
        {
            ("partition a", partition, (n, c) => store.In("a").LatestAsync(n, c)),
            ("table", table, (n, c) => store.LatestAsync(n, c)),
        })
        {
            var first = await latest(1000, null);
            Check.Sequence(expected[..1000], first.Items.Select(x => x.Value.Id), $"{because}: LatestAsync(1000) of the {what}, newest first (N-2).");
            var times = first.Items.Select(x => x.AddedAt!.Value).ToArray();
            Check.Sequence(times.OrderDescending(), times, $"{because}: AddedAt in the {what} follows the order of creation.");
            Assert.True(times.All(t => t >= Start), $"{because}: AddedAt is not before the time on the clock.");
            var rest = await latest(1000, Check.NotNull(first.Cursor, $"{because}: more records follow in the {what}."));
            Check.Sequence(expected[1000..], rest.Items.Select(x => x.Value.Id), $"{because}: the page after the first 1,000 of the {what}.");
            Check.Null(rest.Cursor, $"{because}: nothing follows the last page of the {what}.");
        }

        var exact = await store.In("a").Query().NewestFirst().PageAsync(1000, (await store.In("a").LatestAsync(1)).Cursor);
        Check.Sequence(partition[1..], exact.Items.Select(x => x.Value.Id), $"{because}: after a page of one, a page of 1,000 holds exactly the rest of partition a.");
        Check.Null(exact.Cursor, $"{because}: a full page that ends with the oldest record has no cursor (Q-9).");
    }
}

public sealed class NewestFirstEdgeCaseTests_Fake() : NewestFirstEdgeCaseTests(null);

public sealed class NewestFirstEdgeCaseTests_FakeWithShortPages() : NewestFirstEdgeCaseTests(FakePaging.ShortAndEmpty);
