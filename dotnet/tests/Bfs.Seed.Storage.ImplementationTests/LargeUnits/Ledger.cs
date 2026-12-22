namespace Bfs.Seed.Storage.ImplementationTests.LargeUnits;

/// <summary>An item of a run. All items of a run change together, so one stamp per run tells whether a reader saw a unit half applied.</summary>
public sealed record Entry(string Tenant, string Id, string Run, string Stamp)
{
    /// <summary>Unique within the partition.</summary>
    public string? Slot { get; init; }

    /// <summary>Unique in the table.</summary>
    public string? Code { get; init; }

    public string? Text { get; init; }

    public int Touched { get; init; }

    public FileRef? Receipt { get; init; }
}

/// <summary>A second kind in the table of <see cref="Entry"/>, without indexes.</summary>
public sealed record RunHead(string Tenant, string Id, string Stamp, int Items);

/// <summary>A type without anything that depends on its values, for writes that do not read.</summary>
public sealed record Bare(string Pk, string Id, int Number = 0);

public static class Ledger
{
    public const string Table = "ledger";
    public const string BareTable = "bare";

    public static Action<IServiceCollection> On(string table = Table, string bare = BareTable, bool large = true, JobLog? jobs = null, Action<SentinelStorageOptions>? options = null) => services =>
    {
        services.AddSingleton(jobs ?? new JobLog());
        services.AddJobQueue("mail", q => q.Job<SendMail>("send-mail"));
        services.AddJobHandler<SendMail, MailHandler>();
        if (options is not null)
            services.Configure(options);
        services.AddStore<Entry>(table, s =>
        {
            s.Kind("Entry").Partition(e => e.Tenant).Key(e => e.Id)
                .Index(e => e.Run).Index(e => e.Stamp)
                .UniqueIndex(e => e.Slot)
                .UniqueIndex(e => e.Code, IndexScope.Global)
                .TrackAdded(acrossPartitions: true);
            if (large)
                s.LargeUnitsOfWork();
        });

        // U-8: the declaration of Entry holds for the table.
        services.AddStore<RunHead>(table, s => s.Kind("Run").Partition(r => r.Tenant).Key(r => r.Id));
        services.AddStore<Bare>(bare, s =>
        {
            s.Partition(b => b.Pk).Key(b => b.Id);
            if (large)
                s.LargeUnitsOfWork();
        });
    };

    public static Env Start(bool large = true) => new(On(large: large));

    public static string Key(int number) => $"e{number:0000}";

    public static Entry Item(int number, string run = "r1", string stamp = "s0", string tenant = "t") => new(tenant, Key(number), run, stamp);

    /// <summary>The library rows of large units of work in a partition: gate and journal.</summary>
    public static (TableRow? Gate, TableRow? Journal) Protocol(Env env, string partition = "t", string table = Table)
    {
        var rows = env.Tables.Rows(table).Where(r => r.PartitionKey == partition).ToList();
        return (rows.SingleOrDefault(r => r.RowKey == "~wg"), rows.SingleOrDefault(r => r.RowKey == "~wj"));
    }

    public static string? State(Env env, string partition = "t", string table = Table) => Protocol(env, partition, table).Journal?.Columns["State"] as string;

    /// <summary>
    /// What holds for the raw rows whenever no unit is committed and unfinished: gate and journal agree (U-16), every record has
    /// exactly its index rows (I-1), and nothing of a journal is left.
    /// </summary>
    public static string? Problem(Env env, string table = Table)
    {
        var rows = env.Tables.Rows(table);
        foreach (var partition in rows.Where(r => !r.PartitionKey.StartsWith('~')).GroupBy(r => r.PartitionKey))
        {
            var gate = partition.Any(r => r.RowKey == "~wg");
            var journal = partition.SingleOrDefault(r => r.RowKey == "~wj");
            var state = journal?.Columns["State"] as string;
            if (state == "committed")
                continue;
            if (gate != (state == "idle"))
                return $"{partition.Key}: gate {(gate ? "open" : "closed")} but the journal is {state ?? "missing"}";

            // This runs after every write of a schedule (LargeUnitScheduleTests), so it goes through the rows once and compares
            // keys as storage does, character by character.
            var entries = partition.Where(r => r.RowKey.StartsWith("(Entry)", StringComparison.Ordinal)).ToList();
            var index = partition.Where(r => r.RowKey.StartsWith("~(Entry)", StringComparison.Ordinal)).ToList();
            var keys = entries.Select(e => e.RowKey).ToHashSet(StringComparer.Ordinal);
            foreach (var row in index)
            {
                if (!keys.Contains((string)row.Columns["_rk"]))
                    return $"{partition.Key}: index row {row.RowKey} without its record";
            }

            var byRecord = index.ToLookup(i => (string)i.Columns["_rk"], i => i.RowKey, StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                var own = byRecord[entry.RowKey].ToList();
                var expected = 3 + (entry.Columns.ContainsKey("Slot") ? 1 : 0);
                if (own.Count != expected)
                    return $"{partition.Key}: {entry.RowKey} has {own.Count} index rows instead of {expected}: {string.Join(" ", own)}";
                if (!own.Any(o => o.StartsWith("~(Entry)iRun,", StringComparison.Ordinal) && o.Contains((string)entry.Columns["Run"], StringComparison.Ordinal)))
                    return $"{partition.Key}: {entry.RowKey} lacks the index row of its run";
                if (!own.Any(o => o.StartsWith("~(Entry)iStamp,", StringComparison.Ordinal) && o.Contains((string)entry.Columns["Stamp"], StringComparison.Ordinal)))
                    return $"{partition.Key}: {entry.RowKey} lacks the index row of its stamp";
            }
        }

        return null;
    }

    /// <summary>Nothing is under way anywhere: no journal blob, no marker, every journal idle.</summary>
    public static string? Leftovers(Env env, string table = Table)
    {
        var rows = env.Tables.Rows(table);
        if (rows.FirstOrDefault(r => r.RowKey == "~wj" && (string)r.Columns["State"] != "idle") is { } journal)
            return $"the journal of {journal.PartitionKey} is {journal.Columns["State"]}";
        if (rows.FirstOrDefault(r => r.PartitionKey == "~w") is { } marker)
            return $"a marker for {marker.RowKey} is left";
        if (env.Tables.Blobs.Keys.FirstOrDefault(b => b.Contains("/unit-")) is { } blob)
            return $"the journal blob {blob} is left";
        return null;
    }
}
