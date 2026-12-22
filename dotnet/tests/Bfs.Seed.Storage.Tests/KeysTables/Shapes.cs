using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.KeysTables;

/// <summary>A row of a table from before the library: the record carries PartitionKey and RowKey as the other code wrote them.</summary>
public sealed record RawRow(string Pk, string Rk)
{
    public string? Text { get; init; }

    public int Number { get; init; }

    public string? Mail { get; init; }

    public string? City { get; init; }

    public static void Declare(StoreBuilder<RawRow> store) => store.RawKeys().Partition(x => x.Pk).Key(x => x.Rk);

    public static void DeclareWithIndexes(StoreBuilder<RawRow> store) => store.RawKeys().Partition(x => x.Pk).Key(x => x.Rk)
        .Index(x => x.City)
        .UniqueIndex(x => x.Text)
        .UniqueIndex(x => x.Mail, IndexScope.Global, s => s.Trim().ToLowerInvariant())
        .TrackAdded(acrossPartitions: true);
}

/// <summary>A timeline of a typical app: PartitionKey "tu|{tenant}|{user}", RowKey "{reverse ticks}|{guid:N}".</summary>
public sealed record TimelineEntry(string TenantId, string UserId, long ReverseTicks, Guid Id)
{
    public string? Prompt { get; init; }

    public static void Declare(StoreBuilder<TimelineEntry> store) => store.RawKeys()
        .PartitionFormat("tu|{0}|{1}", x => x.TenantId, x => x.UserId)
        .KeyFormat("{0:D19}|{1:N}", x => x.ReverseTicks, x => x.Id);
}

/// <summary>A user as a typical users table holds it in partition "global".</summary>
public sealed record GlobalUser(string Id, string Name, string EMail)
{
    public static void Declare(StoreBuilder<GlobalUser> store) => store
        .SinglePartition("global").Key(x => x.Id).UniqueIndex(x => x.EMail, IndexScope.Global).ConfineToPartitions();

    public static void DeclareUnconfined(StoreBuilder<GlobalUser> store) => store
        .SinglePartition("global").Key(x => x.Id).UniqueIndex(x => x.EMail, IndexScope.Global);
}

/// <summary>The copy of a user in partition "tenant:{tenantId}" of the same table.</summary>
public sealed record TenantUser(string TenantId, string Id, string Name, string EMail)
{
    public static void Declare(StoreBuilder<TenantUser> store) => store.RawKeys()
        .PartitionFormat("tenant:{0}", x => x.TenantId).Key(x => x.Id).Index(x => x.Name).ConfineToPartitions();
}

public static class KeysTablesExtensions
{
    /// <summary>Runs ReindexAsync of one type in a migration of its own and returns the number of records read.</summary>
    public static async Task<int> ReindexAsync<T>(this StorageEnvironment environment, Action<IServiceCollection> stores, Action<SentinelStorageOptions>? configure = null) where T : class
    {
        var count = 0;
        var migrations = environment.NewTable();
        await using var host = new TestHost(environment, environment.Time, s =>
        {
            stores(s);
            s.AddSingleton(new MigrationScript().On(FirstMigration.Name, async context => count = await context.ReindexAsync<T>()));
            s.AddMigration<FirstMigration>();
        }, o =>
        {
            o.MigrationsTable = migrations;
            configure?.Invoke(o);
        });
        await host.MigrateAsync();
        return count;
    }

    public static async Task<IReadOnlyList<Stored<T>>> AllPagesAsync<T>(this IStoreQuery<T> query, int size) where T : class
    {
        var all = new List<Stored<T>>();
        string? cursor = null;
        do
        {
            var page = await query.PageAsync(size, cursor);
            all.AddRange(page.Items);
            cursor = page.Cursor;
            Assert.True(cursor is null || page.Items.Count == size, $"A page that is not the last has {page.Items.Count} of {size} records (Q-9).");
            Assert.True(all.Count < 10_000, "The cursors lead nowhere.");
        }
        while (cursor is not null);
        return all;
    }
}
