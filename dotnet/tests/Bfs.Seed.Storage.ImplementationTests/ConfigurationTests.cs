namespace Bfs.Seed.Storage.ImplementationTests;

public sealed class ConfigurationTests
{
    public sealed class Bad
    {
        public string Pk { get; set; } = "";
        public string Id { get; set; } = "";
        public int Größe { get; set; }
        public object? Thing { get; set; }
        public Dictionary<string, FileRef>? Deep { get; set; }
        public string Computed => Pk;
        public DateTime? Maybe { get; set; }
    }

    public sealed record Good(string Pk, string Id, int Number = 5)
    {
        public Type Other => typeof(int);
    }

    public sealed class Closed
    {
        private Closed()
        {
        }

        public string Pk { get; set; } = "";
    }

    private static void Wrong<T>(Action<StoreBuilder<T>> configure, string table = "table", Action<IServiceCollection>? before = null) where T : class
    {
        var services = new ServiceCollection();
        before?.Invoke(services);
        Assert.Throws<StoreConfigurationException>(() => services.AddStore(table, configure));
    }

    [Fact]
    public void Wrong_declarations()
    {
        static StoreBuilder<Bad> Fine(StoreBuilder<Bad> s) => s.Partition(b => b.Pk).Key(b => b.Id).Column(b => b.Größe, "Size").Ignore(b => b.Deep);
        new ServiceCollection().AddStore<Bad>("table", s => Fine(s));
        Wrong<Bad>(s => s.Key(b => b.Id).Column(b => b.Größe, "Size").Ignore(b => b.Deep));
        Wrong<Bad>(s => s.Partition(b => b.Pk).Column(b => b.Größe, "Size").Ignore(b => b.Deep));
        Wrong<Bad>(s => s.Partition(b => b.Pk).Key(b => b.Id).Ignore(b => b.Deep));
        Wrong<Bad>(s => s.Partition(b => b.Pk).Key(b => b.Id).Column(b => b.Größe, "Size"));
        Wrong<Bad>(s => Fine(s), "ab");
        Wrong<Bad>(s => Fine(s), "1abc");
        Wrong<Bad>(s => Fine(s), "a-bc");
        Wrong<Bad>(s => Fine(s).Index(b => b.Thing));
        Wrong<Bad>(s => Fine(s).Index(b => b.Größe).Index(b => b.Größe));
        Wrong<Bad>(s => Fine(s).Index(b => b.Größe, name: "$x"));
        Wrong<Bad>(s => Fine(s).Index(b => b.Pk.Length));
        Wrong<Bad>(s => Fine(s).Index(b => b.Computed));
        Wrong<Bad>(s => Fine(s).UniqueIndex(b => b.Größe, normalize: x => x));
        Wrong<Bad>(s => Fine(s).Column(b => b.Id, "RowKey"));
        Wrong<Bad>(s => Fine(s).Column(b => b.Id, "_x"));
        Wrong<Bad>(s => Fine(s).Column(b => b.Id, "Pk"));
        Wrong<Bad>(s => Fine(s).Kind("a b"));
        Wrong<Bad>(s => Fine(s).Kind(new string('a', 51)));
        Wrong<Bad>(s => Fine(s).Ignore(b => b.Id));
        Wrong<Closed>(s => s.SinglePartition("x").Key(c => c.Pk));
        Wrong<Bad>(s => Fine(s), before: v => v.AddStore<Bad>("other", s => Fine(s)));
        Wrong<Bad>(s => Fine(s), before: v => v.AddStore<Good>("Table", s => s.Partition(g => g.Pk).Key(g => g.Id)));
        Wrong<Bad>(s => Fine(s).Kind("K"), before: v => v.AddStore<Good>("table", s => s.Kind("K").Partition(g => g.Pk).Key(g => g.Id)));
    }

    [Fact]
    public async Task Constructor_defaults_for_missing_columns()
    {
        var env = new Env(s => s.AddStore<Good>("good", b => b.Partition(g => g.Pk).Key(g => g.Id)));
        await env.Tables.ExecuteAsync("good", [new RowOperation(RowOperationKind.Insert, "p", "i", new Dictionary<string, object>())]);
        Assert.Equal(new Good("p", "i"), (await env.Store<Good>().In("p").GetAsync("i"))!.Value);
        Assert.Equal(1, await env.Store<Good>().In("p").Query().Where(g => g.Number == 5).CountAsync());
        Assert.Equal(1, await env.Store<Good>().In("p").Query().Where(g => g.Id == "i").CountAsync());
        Assert.Equal(1, await env.Store<Good>().QueryAllPartitions().AllowScan().Where(g => g.Pk == "p").CountAsync());
    }
}
