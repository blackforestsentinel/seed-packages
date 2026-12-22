using System.Globalization;
using Bfs.Seed.Storage.Tests.KeysTables;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.SequencesExpiry;

/// <summary>A date as text, so that it is encoded and can lie in a blob.</summary>
public sealed class DateText(ColumnComparisons comparisons) : IColumnCodec<DateTimeOffset, string>
{
    public ColumnComparisons Comparisons => comparisons;

    public string Encode(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    public DateTimeOffset Decode(string column) => DateTimeOffset.Parse(column, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}

/// <summary>SPEC E-10: purging by a scan of the store.</summary>
[Trait("Area", "Expiry")]
[Trait("Rule", "E-10")]
public abstract class ExpiryScanTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private static void Declare(StoreBuilder<Session> store) => store
        .Partition(s => s.User).Key(s => s.Id).ExpiresAt(s => s.ExpiresAt, o => o.PurgeByScan())
        .UniqueIndex(s => s.Token, IndexScope.Global).UniqueIndex(s => s.Slot).Index(s => s.Tag).TrackAdded(acrossPartitions: true);

    private DateTimeOffset In(TimeSpan time) => Time.GetUtcNow() + time;

    private static Session Create(string user, string id, DateTimeOffset? expiresAt) => new(user, id, expiresAt) { Token = $"{user}-{id}", Slot = id, Tag = "t" };

    private async Task<string[]> RowsAsync(string prefix = "") =>
        [.. (await RawRowsAsync()).Where(r => prefix.Length == 0 ? !r.PartitionKey.StartsWith('~') && !r.RowKey.StartsWith('~') : r.PartitionKey.StartsWith(prefix, StringComparison.Ordinal)).Select(r => $"{r.PartitionKey}/{r.RowKey}")];

    [StorageFact]
    [Trait("Rule", "E-2")]
    [Trait("Rule", "E-5")]
    public async Task Purge_finds_what_is_due_without_listing_rows_and_removes_it_completely()
    {
        var log = new PurgeLog();
        var host = Host(s => s.AddLogged(log).AddStore<Session>(Table, Declare));
        var store = host.Store<Session>();
        var gone = Create("ann", "gone", In(Hour)) with { Body = new string('x', 40_000) };
        await store.AddAsync(gone);
        await store.AddAsync(Create("bob", "gone", In(Hour)));
        await store.AddAsync(Create("ann", "later", In(Hour + TimeSpan.FromTicks(1))));
        await store.AddAsync(Create("ann", "never", null));
        await store.In("ann").ModifyAsync("later", s => s with { Body = "changed" });
        Check.Equal(0, (await RowsAsync("~x(")).Length, "No write lists a record.");

        Time.Advance(Hour);
        Check.Null(await store.In("ann").GetAsync("gone"), "Expired records are invisible as ever.");
        Check.Equal(2, await host.PurgeAsync(), "Two are due.");

        Check.Sequence(["ann/later", "ann/never"], await RowsAsync(), "The others stay.");
        Check.Equal(2, (await RowsAsync("~u(")).Length, "The claims of the others.");
        Check.Sequence([gone], log.Records.Where(r => r.User == "ann"), "The handler of E-9 got the whole record.");
        Time.Advance(TimeSpan.FromTicks(1));
        Check.Equal(1, await host.Expired().PurgeAsync<Session>(), "One tick later the next.");
        Check.Equal(0, await host.PurgeAsync(), "Nothing more.");
    }

    [StorageFact]
    [Trait("Rule", "E-11")]
    public async Task Purge_finds_records_that_a_release_without_the_expiry_wrote_or_moved_earlier()
    {
        var old = Host<Session>(Session.DeclareForever).Store<Session>();
        var host = Host<Session>(Declare);
        await old.AddAsync(Create("ann", "old", In(Hour)));
        await host.Store<Session>().AddAsync(Create("ann", "moved", In(5 * Hour)));
        await old.In("ann").ModifyAsync("moved", s => s with { ExpiresAt = In(Hour) });

        Time.Advance(Hour);
        Check.Equal(2, await host.PurgeAsync(), "Both, without ReindexAsync.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is left.");
    }

    [StorageFact]
    [Trait("Rule", "K-5")]
    [Trait("Rule", "K-10")]
    [Trait("Rule", "K-11")]
    public async Task Rows_of_other_kinds_other_stores_and_other_code_are_not_touched()
    {
        var past = Time.GetUtcNow() - Hour;
        var host = Host(s => s
            .AddStore<Session>(Table, b => b.Partition(x => x.User).Key(x => x.Id).ExpiresAt(x => x.ExpiresAt, o => o.PurgeByScan()))
            .AddStore<CacheEntry>(Table, b => b.Kind("cache").Partition(x => x.Area).Key(x => x.Key).ExpiresAt(x => x.Until, o => o.PurgeByScan())));
        await host.Store<Session>().AddAsync(new Session("p", "s", past));
        await host.Store<CacheEntry>().AddAsync(new CacheEntry("p", "c", null) { Until = past });
        await WriteRawAsync("p", "(other)x", ("ExpiresAt", past), ("Until", past));

        Check.Equal(1, await host.Expired().PurgeAsync<Session>(), "The store without a kind.");
        Check.Sequence(["p/(cache)c", "p/(other)x"], await RowsAsync(), "Rows of kinds stay, although their column is due.");
        Check.Equal(1, await host.Expired().PurgeAsync<CacheEntry>(), "The store with a kind.");
        Check.Sequence(["p/(other)x"], await RowsAsync(), "A kind this app does not know stays.");
    }

    [StorageFact]
    [Trait("Rule", "K-7")]
    [Trait("Rule", "K-10")]
    public async Task A_confined_store_with_raw_keys_scans_only_its_partitions()
    {
        var past = Time.GetUtcNow() - Hour;
        foreach (var partition in new[] { "s", "s:1", "s:2", "s;", "t:1" })
            await WriteRawAsync(partition, "a|b", ("ExpiresAt", past));
        await WriteRawAsync("s:1", "live", ("ExpiresAt", In(Hour)));
        await WriteRawAsync("s:1", "none", ("Text", "x"));
        var host = Host<Session>(b => b.RawKeys().PartitionFormat("s:{0}", x => x.User).Key(x => x.Id).ConfineToPartitions().ExpiresAt(x => x.ExpiresAt, o => o.PurgeByScan()));

        Check.Equal(2, await host.PurgeAsync(), "Those of partitions s:1 and s:2.");
        Check.Sequence(["s/a|b", "s:1/live", "s:1/none", "s;/a|b", "t:1/a|b"], await RowsAsync(), "All others stay, also the one without the property.");
    }

    [StorageFact]
    [Trait("Rule", "E-4")]
    public async Task Listing_rows_from_before_the_switch_do_no_harm_and_go_when_they_are_due()
    {
        var listing = Host<Session>(Session.Declare).Store<Session>();
        await listing.AddAsync(Create("ann", "due", In(Hour)));
        await listing.AddAsync(Create("ann", "moved", In(Hour)));
        await listing.AddAsync(Create("ann", "later", In(3 * Hour)));
        var host = Host<Session>(Declare);
        await Host<Session>(Session.DeclareForever).Store<Session>().In("ann").ModifyAsync("moved", s => s with { ExpiresAt = In(5 * Hour) });
        Check.Equal(3, (await RowsAsync("~x(")).Length, "The rows from before.");

        Time.Advance(Hour);
        Check.Equal(1, await host.PurgeAsync(), "Only the one that is due by its property, counted once.");
        Check.Sequence(["ann/later", "ann/moved"], await RowsAsync(), "The record that moved stays.");
        Check.Equal(1, (await RowsAsync("~x(")).Length, "The rows that were due are gone; none was added for the record that moved.");
        Time.Advance(2 * Hour);
        Check.Equal(1, await host.PurgeAsync(), "The next.");
        Check.Equal(0, (await RowsAsync("~x(")).Length, "No row is left.");
        Time.Advance(2 * Hour);
        Check.Equal(1, await host.PurgeAsync(), "The one that moved.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is left.");
    }

    [StorageFact]
    [Trait("Rule", "E-7")]
    public async Task ReindexAsync_lists_nothing_while_the_store_scans_and_everything_once_it_does_not()
    {
        var host = Host<Session>(Declare);
        await host.Store<Session>().AddAsync(Create("ann", "s", In(Hour)));
        Check.Equal(1, await Env.ReindexAsync<Session>(s => s.AddStore<Session>(Table, Declare)), "One record.");
        Check.Equal(0, (await RowsAsync("~x(")).Length, "No row is added.");

        Check.Equal(1, await Env.ReindexAsync<Session>(s => s.AddStore<Session>(Table, Session.Declare)), "After switching back.");
        Check.Equal(1, (await RowsAsync("~x(")).Length, "Now it is listed.");
        Time.Advance(Hour);
        Check.Equal(1, await Host<Session>(Session.Declare).PurgeAsync(), "And purged.");
    }

    [StorageTheory]
    [InlineData(ColumnComparisons.None)]
    [InlineData(ColumnComparisons.Order)]
    [Trait("Rule", "M-13")]
    public async Task A_property_with_a_codec_works_whether_the_server_can_compare_it_or_not(ColumnComparisons comparisons)
    {
        var host = Host<Session>(b => b.Partition(x => x.User).Key(x => x.Id).ExpiresAt(x => x.ExpiresAt, o => o.PurgeByScan()).Column(x => x.ExpiresAt, new DateText(comparisons)));
        await host.Store<Session>().AddAsync(new Session("ann", "due", In(Hour)));
        await host.Store<Session>().AddAsync(new Session("ann", "later", In(2 * Hour)));
        await host.Store<Session>().AddAsync(new Session("ann", "never", null));
        Time.Advance(Hour);

        Check.Equal(1, await host.PurgeAsync(), "One is due.");
        Check.Sequence(["later", "never"], (await host.Store<Session>().In("ann").Query().ToListAsync()).Select(s => s.Value.Id), "The others are visible.");
    }

    [StorageFact]
    [Trait("Rule", "E-1")]
    public async Task A_DateTime_property_is_compared_as_UTC()
    {
        var host = Host<CacheEntry>(b => b.Partition(x => x.Area).Key(x => x.Key).ExpiresAt(x => x.Made, o => o.PurgeByScan()));
        await host.Store<CacheEntry>().AddAsync(new CacheEntry("a", "due", In(Hour).UtcDateTime));
        await host.Store<CacheEntry>().AddAsync(new CacheEntry("a", "later", In(Hour).UtcDateTime.AddTicks(1)));
        Time.Advance(Hour);

        Check.Equal(1, await host.PurgeAsync(), "One is due.");
        Check.Sequence(["a/later"], await RowsAsync(), "The other stays.");
    }

    [Fact]
    [Trait("Rule", "M-9")]
    public void It_does_not_combine_with_ExpireAfter_and_the_overload_without_options_is_still_there()
    {
        void Declares(Action<StoreBuilder<CacheEntry>> declare) =>
            new ServiceCollection().AddSentinelStorage().AddStore<CacheEntry>(Table, b => declare(b.Partition(x => x.Area).Key(x => x.Key)));

        Check.Throws<StoreConfigurationException>(() => Declares(b => b.ExpiresAt(x => x.Until, o => o.PurgeByScan()).ExpireAfter(Hour)), "ExpireAfter behind it.");
        Check.Throws<StoreConfigurationException>(() => Declares(b => b.ExpireAfter(Hour).ExpiresAt(x => x.Until, o => o.PurgeByScan())), "ExpireAfter before it.");
        Check.Throws<StoreConfigurationException>(() => Declares(b => b.ExpiresAt(x => x.Until).ExpiresAt(x => x.Until, o => o.PurgeByScan())), "ExpiresAt twice.");
        Check.Throws<ArgumentNullException>(() => Declares(b => b.ExpiresAt(x => x.Until, null!)), "No options.");
        Declares(b => b.ExpiresAt(x => x.Until, _ => { }).ExpireAfter(Hour));
        Check.Equal(1, typeof(StoreBuilder<CacheEntry>).GetMethods().Count(m => m.Name == "ExpiresAt" && m.GetParameters().Length == 1), "Apps compiled against the method with one parameter still find it.");
    }
}

public sealed class ExpiryScanTests_Fake() : ExpiryScanTests(new FakeEnvironment());

[Trait("Backend", "InMemory")]
public sealed class ExpiryScanTests_InMemory() : ExpiryScanTests(new InMemoryEnvironment());

[Trait("Category", "Azurite")]
public sealed class ExpiryScanTests_Azurite() : ExpiryScanTests(new AzuriteEnvironment());

/// <summary>SPEC E-10: what it costs.</summary>
[Trait("Area", "Expiry")]
[Trait("Rule", "E-10")]
public sealed class ExpiryScanCostTests() : FakeStorageTest
{
    [StorageFact]
    [Trait("Rule", "W-2")]
    public async Task An_add_is_one_call_and_the_server_returns_only_what_is_due()
    {
        var hour = TimeSpan.FromHours(1);
        var host = Host<CacheEntry>(b => b.Partition(x => x.Area).Key(x => x.Key).ExpiresAt(x => x.Until, o => o.PurgeByScan()));
        var cache = host.Store<CacheEntry>();
        for (var i = 0; i < 10; i++)
            await cache.AddAsync(new CacheEntry("a", $"k{i}", null) { Until = Time.GetUtcNow() + (i < 2 ? hour : 2 * hour), Value = "v" });
        await cache.AddAsync(new CacheEntry("a", "never", null));
        Check.Equal(11, host.Fake.Calls.Count, $"One call per add. Calls:\n{host.Fake.Log}");
        host.Fake.ClearLog();

        Time.Advance(hour);
        Check.Equal(2, await host.PurgeAsync(), "Two are due.");

        var queries = host.Fake.Calls.Where(c => c.Kind == CallKind.Query).ToList();
        Check.Sequence([2, 0], queries.Select(q => q.RowsReturned), $"The scan returns the two, the look for old listing rows none. Calls:\n{host.Fake.Log}");
        Assert.DoesNotContain("Value", queries[0].Columns!);
    }
}
