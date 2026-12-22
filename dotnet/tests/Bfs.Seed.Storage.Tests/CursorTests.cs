using System.Text;
using System.Web;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC Q-16: cursors on their way through requests, instances and clients.</summary>
[Trait("Area", "Queries")]
public abstract class CursorTests(StorageEnvironment environment) : StorageTest(environment)
{
    private const int Count = 30;

    /// <summary>A query for a tenant (a partition), and whether it stays in it. Every one has a condition some records fail.</summary>
    private static readonly Dictionary<string, (Func<IStore<Item>, string, IStoreQuery<Item>> Query, bool AllPartitions)> Queries = new()
    {
        ["key"] = ((s, t) => s.In(t).Query().Where(x => x.Active), false),
        ["key range"] = ((s, t) => s.In(t).Query().Where(x => string.Compare(x.Id, "003") > 0 && x.Active), false),
        ["index range in key order"] = ((s, t) => s.In(t).Query().Where(x => x.Number >= -2 && x.Active), false),
        ["ascending index"] = ((s, t) => s.In(t).Query().OrderBy(x => x.Number).Where(x => x.Active), false),
        ["ascending index with nulls"] = ((s, t) => s.In(t).Query().OrderBy(x => x.Finished).Where(x => x.Active), false),
        ["descending index"] = ((s, t) => s.In(t).Query().OrderByDescending(x => x.Score).Where(x => x.Active), false),
        ["newest first"] = ((s, t) => s.In(t).Query().NewestFirst().Where(x => x.Active), false),
        ["newest first across partitions"] = ((s, _) => s.QueryAllPartitions().NewestFirst().AllowScan().Where(x => x.Active), true),
        ["all partitions"] = ((s, _) => s.QueryAllPartitions().AllowScan().Where(x => x.Active), true),
    };

    public static TheoryData<string> Orders => [.. Queries.Keys];

    /// <summary>A newly started instance of the app.</summary>
    private TestHost Restart() => Host<Item>(s =>
    {
        Item.DeclareWithIndexes(s);
        s.TrackAdded(acrossPartitions: true);
    });

    private async Task ArrangeAsync()
    {
        var store = Restart().Store<Item>();
        foreach (var tenant in new[] { "g", "h" })
        {
            await QueryTests.AddAllAsync(store.In(tenant), ItemConditions.Items(Count, seed: 31, tenant).OrderBy(x => x.Reference).ThenBy(x => x.Id));
            Time.Advance(TimeSpan.FromSeconds(1));
        }
    }

    [StorageTheory, MemberData(nameof(Orders))]
    [Trait("Rule", "Q-16")]
    [Trait("Rule", "Q-10")]
    [Trait("Rule", "N-3")]
    public async Task Every_page_can_come_from_another_instance_months_later_and_more_than_once(string order)
    {
        await ArrangeAsync();
        var query = Queries[order].Query;
        var expected = await query(Restart().Store<Item>(), "g").ToListAsync();
        Assert.True(expected.Count > 10, $"{order}: the test needs several pages.");

        var all = new List<Stored<Item>>();
        string? cursor = null;
        do
        {
            var page = await ReadAsync(cursor);
            if (cursor is not null)
            {
                Time.Advance(TimeSpan.FromDays(100));
                var again = await ReadAsync(cursor);
                Check.Sequence(page.Items, again.Items, $"{order}: the same cursor again, 100 days later and in another instance.");
            }

            all.AddRange(page.Items);
            cursor = page.Cursor;
            Assert.True(all.Count <= expected.Count, $"{order}: the pages give more records than there are.");
            if (cursor is not null)
            {
                Check.Equal(cursor, Uri.EscapeDataString(cursor), $"{order}: a cursor needs no escaping in a URL.");
                cursor = HttpUtility.ParseQueryString(new Uri($"https://app.invalid/items?cursor={cursor}&size=4").Query)["cursor"];
                Check.Equal(page.Cursor, cursor, $"{order}: the cursor after it went through a URL without escaping.");
            }
        }
        while (cursor is not null);

        Check.Sequence(expected, all, $"{order}: all pages, each read by a newly started instance, compared with ToListAsync.");

        async Task<Page<Item>> ReadAsync(string? from)
        {
            await using var host = Restart();
            var page = await query(host.Store<Item>(), "g").PageAsync(4, from);
            if (Env is FakeEnvironment)
            {
                Assert.True(!host.Fake.Calls.Any(c => c.Kind is CallKind.Execute or CallKind.WriteBlob or CallKind.DeleteBlob), $"{order}: nothing is kept in storage for a cursor. Calls:\n{host.Fake.Log}");
            }

            return page;
        }
    }

    [StorageTheory, MemberData(nameof(Orders))]
    [Trait("Rule", "Q-16")]
    public async Task A_manipulated_cursor_never_leads_out_of_the_query(string order)
    {
        await ArrangeAsync();
        var (query, allPartitions) = Queries[order];
        var store = Restart().Store<Item>();
        var expected = await query(store, "g").ToListAsync();
        var cursors = new List<string>();
        for (string? cursor = null; (cursor = (await query(store, "g").PageAsync(4, cursor)).Cursor) is not null;)
        {
            cursors.Add(cursor);
        }

        // Cursors of every other query, for both tenants, changed or not.
        var foreign = new List<string>();
        foreach (var (name, other) in Queries)
        {
            foreach (var tenant in new[] { "g", "h" })
            {
                if (name != order || (tenant == "h" && !allPartitions))
                {
                    var cursor = (await other.Query(store, tenant).PageAsync(4)).Cursor!;
                    await Check.ThrowsAsync<ArgumentException>(() => query(store, "g").PageAsync(4, cursor), $"{order}: an unchanged cursor of the query '{name}' for tenant {tenant}.");
                    foreign.Add(cursor);
                }
            }
        }

        var random = new Random(32);
        for (var round = 0; round < (Env is FakeEnvironment ? 400 : 60); round++)
        {
            var source = random.Next(3) == 0 ? foreign : cursors;
            var (cursor, how) = Manipulate(random, source[random.Next(source.Count)], foreign[random.Next(foreign.Count)]);
            var what = $"{order}, round {round}, {(source == foreign ? "foreign cursor" : "own cursor")}, {how}: {cursor}";
            Page<Item>? page = null;
            var exception = await Check.Capture(async () => page = await query(store, "g").PageAsync(4, cursor));

            Assert.True(exception is null or ArgumentException, $"{what}\nOnly an ArgumentException or another position in the same query is allowed, but was: {exception}");
            if (page is not null)
            {
                Check.Sequence([], page.Items.Except(expected).Select(x => $"{x.Value.Group}/{x.Value.Id}"), $"{what}\nRecords outside of the partition or the conditions of the query.");
                Assert.True(page.Items.Count <= 4 && page.Items.Distinct().Count() == page.Items.Count, $"{what}\nA page of 4 with {page.Items.Count} records, or with the same record twice.");
            }
        }
    }

    private static (string Cursor, string How) Manipulate(Random random, string cursor, string other)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_.~";
        var position = random.Next(cursor.Length);
        var text = new StringBuilder(cursor);
        switch (random.Next(8))
        {
            case 0:
                text[position] = alphabet[random.Next(alphabet.Length)];
                return (text.ToString(), $"character {position} changed");
            case 1:
                return (cursor[..position], $"cut off after {position} characters");
            case 2:
                return (cursor[(position + 1)..], $"first {position + 1} characters removed");
            case 3:
                return (text.Insert(position, alphabet[random.Next(alphabet.Length)]).ToString(), $"character inserted at {position}");
            case 4:
                return (cursor + cursor[..random.Next(1, cursor.Length)], "extended");
            case 5:
                return (cursor[..position] + other[Math.Min(position, other.Length)..], $"continued after {position} characters with a cursor of another query");
            case 6:
                return (text.Append("%27'\n ä"[random.Next(7)]).ToString(), "a character that needs escaping at the end");
            default:
                // What somebody does who recognizes Base64: replace the tenant or a digit inside.
                try
                {
                    var bytes = Convert.FromBase64String(cursor.Replace('-', '+').Replace('_', '/').PadRight((cursor.Length + 3) / 4 * 4, '='));
                    var content = Encoding.Latin1.GetString(bytes);
                    content = random.Next(2) == 0 ? content.Replace('g', 'h') : content.Replace((char)('0' + random.Next(10)), (char)('0' + random.Next(10)));
                    return (Convert.ToBase64String(Encoding.Latin1.GetBytes(content)).TrimEnd('=').Replace('+', '-').Replace('/', '_'), "decoded as Base64 and changed inside");
                }
                catch (FormatException)
                {
                    return (cursor.Replace('g', 'h'), "every g replaced by h");
                }
        }
    }
}

public sealed class CursorTests_Fake() : CursorTests(new FakeEnvironment());

public sealed class CursorTests_FakeWithShortPages() : CursorTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class CursorTests_Azurite() : CursorTests(new AzuriteEnvironment());
