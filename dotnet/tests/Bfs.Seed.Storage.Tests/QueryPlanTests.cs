namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC Q-7: the access path. Explain never touches storage.</summary>
[Trait("Area", "Queries")]
public sealed class QueryPlanTests() : FakeStorageTest
{
    private static readonly DateOnly Day = new(2026, 1, 1);
    private static readonly string[] Names = ["a", "b"];

    private static readonly Dictionary<string, (Func<IPartition<Shift>, IStoreQuery<Shift>> Query, QueryPlan Plan)> Plans = new()
    {
        ["no condition"] = (p => p.Query(), Scan()),
        ["all key parts"] = (p => p.Query().Where(x => x.Day == Day && x.Slot == 1), new(AccessPath.PointRead, null, false)),
        ["all key parts in two Where calls, the other way round"] = (p => p.Query().Where(x => x.Slot == 1).Where(x => x.Day == Day), new(AccessPath.PointRead, null, false)),
        ["all key parts and an indexed property"] = (p => p.Query().Where(x => x.Worker == "a" && x.Day == Day && x.Slot == 1), new(AccessPath.PointRead, null, false)),
        ["all key parts and an order by index"] = (p => p.Query().Where(x => x.Day == Day && x.Slot == 1).OrderBy(x => x.Area), new(AccessPath.PointRead, null, false)),
        ["the first key part"] = (p => p.Query().Where(x => x.Day == Day), KeyRange()),
        ["a range of the first key part"] = (p => p.Query().Where(x => x.Day >= Day && x.Day < Day.AddDays(7)), KeyRange()),
        ["the first key part and a range of the second"] = (p => p.Query().Where(x => x.Day == Day && x.Slot > 1), KeyRange()),
        ["the first key part and an indexed property"] = (p => p.Query().Where(x => x.Worker == "a" && x.Day > Day), KeyRange()),
        ["the second key part"] = (p => p.Query().Where(x => x.Slot == 1), Scan()),
        ["the second key part and an indexed property"] = (p => p.Query().Where(x => x.Slot == 1 && x.Worker == "a"), Index("Worker")),
        ["equality on an index"] = (p => p.Query().Where(x => x.Worker == "a"), Index("Worker")),
        ["range on an index"] = (p => p.Query().Where(x => string.Compare(x.Worker, "m") > 0), Index("Worker")),
        ["StartsWith on an index"] = (p => p.Query().Where(x => x.Worker!.StartsWith("a")), Index("Worker")),
        ["Contains on an index"] = (p => p.Query().Where(x => Names.Contains(x.Worker)), Index("Worker")),
        ["range on a descending index"] = (p => p.Query().Where(x => x.Level > 1), Index("Level")),
        ["two indexes: the one declared first"] = (p => p.Query().Where(x => x.Area == "a" && x.Worker == "b"), Index("Worker")),
        ["a unique index before plain ones"] = (p => p.Query().Where(x => x.Worker == "b" && x.Code == "a"), Index("ByCode")),
        ["Contains on a unique index"] = (p => p.Query().Where(x => Names.Contains(x.Code)), Index("ByCode")),
        ["range on a unique index"] = (p => p.Query().Where(x => string.Compare(x.Code, "m") > 0), Scan()),
        ["StartsWith on a unique index"] = (p => p.Query().Where(x => x.Code!.StartsWith("a")), Scan()),
        ["range on a unique index and equality on a plain one"] = (p => p.Query().Where(x => string.Compare(x.Code, "m") > 0 && x.Area == "a"), Index("Area")),
        ["equality on a unique index with normalize"] = (p => p.Query().Where(x => x.Mail == "a"), Scan()),
        ["equality on a global unique index"] = (p => p.Query().Where(x => x.Passport == "a"), Scan()),
        ["order by index"] = (p => p.Query().OrderBy(x => x.Area), Index("Area")),
        ["order by descending index"] = (p => p.Query().OrderByDescending(x => x.Level), Index("Level")),
        ["order by index and equality on another"] = (p => p.Query().Where(x => x.Worker == "a").OrderBy(x => x.Area), Index("Area")),
        ["order by index and the first key part"] = (p => p.Query().Where(x => x.Day == Day).OrderBy(x => x.Area), Index("Area")),
        ["indexes joined by ||"] = (p => p.Query().Where(x => x.Worker == "a" || x.Area == "a"), Scan()),
        ["key joined by ||"] = (p => p.Query().Where(x => x.Day == Day || x.Slot == 1), Scan()),
        ["nested &&"] = (p => p.Query().Where(x => x.Hours > 1 && (x.Hours < 5 && x.Worker == "a")), Index("Worker")),
        ["|| inside of &&"] = (p => p.Query().Where(x => (x.Hours == 1 || x.Worker == "b") && x.Area == "a"), Index("Area")),
        ["no index"] = (p => p.Query().Where(x => x.Hours == 1), Scan()),
        ["client condition"] = (p => p.Query().Where(x => x.Worker!.Contains("a")), new(AccessPath.PartitionScan, null, true)),
        ["client condition and an index"] = (p => p.Query().Where(x => x.Area == "a" && x.Worker!.Contains("a")), new(AccessPath.Index, "Area", true)),
    };

    public static TheoryData<string> PlanNames => [.. Plans.Keys];

    [Theory, MemberData(nameof(PlanNames))]
    [Trait("Rule", "Q-7")]
    public void Explain_names_the_access_path(string what)
    {
        var host = NewHost();
        var query = Plans[what].Query(host.Store<Shift>().In("s"));

        Check.Equal(Plans[what].Plan, query.Explain(), $"Plan for: {what}. Key: Day, Slot. Indexes in order of declaration: Worker, Area, Level (descending); unique: ByCode, Mail (normalize), Passport (global).");
        Check.Equal(0, host.Fake.Calls.Count, "Explain must not touch storage.");
    }

    [Fact]
    [Trait("Rule", "Q-7")]
    public void A_text_key_is_restricted_by_equality_range_or_StartsWith()
    {
        var partition = Host<Note>(Note.Declare).Store<Note>().In("f");

        Check.Equal(new QueryPlan(AccessPath.PointRead, null, false), partition.Query().Where(x => x.Id == "a").Explain(), "Id == a.");
        Check.Equal(KeyRange(), partition.Query().Where(x => x.Id.StartsWith("a")).Explain(), "Id.StartsWith(a).");
        Check.Equal(KeyRange(), partition.Query().Where(x => string.Compare(x.Id, "a") > 0).Explain(), "Id > a.");
        Check.Equal(KeyRange(), partition.Query().Where(x => x.Id.StartsWith("a")).OrderBy(x => x.Id).Explain(), "Id.StartsWith(a), ordered by the key.");
        Check.Equal(Scan(), partition.Query().OrderBy(x => x.Id).Explain(), "Ordered by the key.");
        Check.Equal(Scan(), partition.Query().Where(x => x.Id != "a").Explain(), "Id != a restricts nothing.");
    }

    [Fact]
    [Trait("Rule", "Q-7")]
    public void A_query_over_all_partitions_is_a_table_scan_and_Explain_needs_no_permission()
    {
        var store = NewHost().Store<Shift>();

        Check.Equal(new QueryPlan(AccessPath.TableScan, null, false), store.QueryAllPartitions().Explain(), "No condition, no AllowScan().");
        Check.Equal(new QueryPlan(AccessPath.PartitionRange, null, false), store.QueryAllPartitions().Where(x => x.Site == "s" && x.Day == Day && x.Slot == 1).Explain(), "Partition and key given: only that partition is read (Q-21).");
        Check.Equal(new QueryPlan(AccessPath.TableScan, null, false), store.QueryAllPartitions().Where(x => x.Worker == "a").AllowScan().Explain(), "Indexed property.");
        Check.Equal(new QueryPlan(AccessPath.TableScan, null, true), store.QueryAllPartitions().Where(x => x.Worker!.Contains("a")).Explain(), "Client condition.");
    }

    private static QueryPlan Scan() => new(AccessPath.PartitionScan, null, false);

    private static QueryPlan KeyRange() => new(AccessPath.KeyRange, null, false);

    private static QueryPlan Index(string name) => new(AccessPath.Index, name, false);

    private TestHost NewHost() => Host<Shift>(s => s.Partition(x => x.Site).Key(x => x.Day, x => x.Slot)
        .Index(x => x.Worker)
        .UniqueIndex(x => x.Mail, normalize: m => m.ToLowerInvariant())
        .Index(x => x.Area)
        .UniqueIndex(x => x.Passport, IndexScope.Global)
        .UniqueIndex(x => x.Code, name: "ByCode")
        .Index(x => x.Level, descending: true));

    public sealed record Shift(string Site, DateOnly Day, int Slot)
    {
        public string? Worker { get; init; }

        public string? Area { get; init; }

        public string? Code { get; init; }

        public string? Mail { get; init; }

        public string? Passport { get; init; }

        public int Level { get; init; }

        public int Hours { get; init; }
    }
}
