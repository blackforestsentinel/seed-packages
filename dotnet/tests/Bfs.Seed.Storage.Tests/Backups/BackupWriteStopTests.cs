namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// The write stop (BK-49 to BK-53): a short, bounded pause of the app's writes that lets a capture converge. Several
/// hosts stand for several instances of the app; each finds out about the stop by itself.
/// </summary>
[Trait("Area", "Backups")]
public sealed class BackupWriteStopTests() : BackupTestBase(new FakeEnvironment())
{
    /// <summary>A remark is its record, an index row and a newest-first row.</summary>
    private const int RowsPerRemark = 3;

    private static bool ReadsTable(BackendCall call, string table) => call.Kind == CallKind.Query && call.Target == table;

    private static string Show(BackupResult result) =>
        $"{result.Status}, {result.Statistics}, warnings: {string.Join(" | ", result.Warnings.Select(w => $"{w.Code} {w.Subject}: {w.Message}"))}";

    private Task<TableRow?> GateRowAsync() => Raw.GetRowAsync(StateTable, "backup", "gate");

    private async Task<bool> IsStoppedAsync() =>
        await GateRowAsync() is { } row && Time.GetUtcNow() >= (DateTimeOffset)row.Columns["From"] && Time.GetUtcNow() < (DateTimeOffset)row.Columns["Until"];

    private static void Stop(BackupOptions options, BackupQuiesceMode mode)
    {
        options.Quiesce.Mode = mode;
        options.Quiesce.Notice = TimeSpan.FromSeconds(30);
        options.Quiesce.MaxDuration = TimeSpan.FromMinutes(5);
    }

    /// <summary>After every read of the table by a backup of <paramref name="host"/>, another instance writes a record; while writes are stopped, the write is left waiting.</summary>
    private List<Task> WriteAfterEveryRead(TestHost host, TestHost writer)
    {
        var writes = new List<Task>();
        host.Fake.RunAfter(
            c => ReadsTable(c, Table),
            async () =>
            {
                var stopped = await IsStoppedAsync();
                var write = writer.Store<Remark>().AddAsync(new Remark("acme", $"w{writes.Count}", "1", "x"));
                writes.Add(write);
                if (!stopped)
                {
                    await write;
                }
            },
            times: 100);
        return writes;
    }

    private async Task<BackupResult> RunWithClockAsync(TestHost host)
    {
        var run = Backups(host).RunAsync();
        await Env.AdvanceUntilAsync(run, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(5), mustComplete: true);
        return await run.WithinAsync("The stop begins 30 seconds after it was announced; the clock went on for ten minutes.");
    }

    [StorageFact]
    [Trait("Rule", "BK-50")]
    public async Task With_the_default_mode_a_quiet_night_sees_no_write_stop()
    {
        Check.Equal((BackupQuiesceMode.WhenNeeded, TimeSpan.FromMinutes(5)), (new BackupOptions().Quiesce.Mode, new BackupOptions().Quiesce.MaxDuration), "The defaults: a stop when needed, of five minutes at most.");
        var host = BackupHost(o => Stop(o, BackupQuiesceMode.WhenNeeded));
        await Newsroom.ArrangeAsync(host, Time);
        host.Fake.ClearLog();

        var result = await BackUpAsync(host);

        Check.Equal((2, false, TimeSpan.Zero), (result.Statistics.Passes, result.Statistics.Quiesced, result.Statistics.WriteStop), "BK-50: two equal passes need no stop, and none is announced.");
        Assert.DoesNotContain(host.Fake.Calls, c => c.Kind == CallKind.Execute && c.Target == StateTable && c.Operations.Any(o => o.RowKey == "gate"));
    }

    [StorageFact]
    [Trait("Rule", "BK-49")]
    public async Task A_write_stop_lets_the_capture_of_busy_storage_converge()
    {
        Env.TrackFlow();
        var host = BackupHost(o => Stop(o, BackupQuiesceMode.WhenNeeded));
        var writer = BackupHost(o => Stop(o, BackupQuiesceMode.WhenNeeded));
        await Newsroom.ArrangeAsync(host, Time);
        var writes = WriteAfterEveryRead(host, writer);

        var result = await RunWithClockAsync(host);

        Check.Equal(
            (BackupStatus.Succeeded, SnapshotConsistency.Consistent, 4, true), (result.Status, result.Snapshot!.Consistency, result.Statistics.Passes, result.Snapshot.Quiesced),
            $"BK-49: passes one and two differed, so writes were stopped, and passes three and four were equal ({Show(result)}).");
        Assert.True(result.Statistics.WriteStop <= TimeSpan.FromMinutes(5), $"BK-51: the stop lasted {result.Statistics.WriteStop}, within MaxDuration.");
        Check.Null(await GateRowAsync(), "BK-49: the stop is withdrawn when the capture is done.");

        await Env.AdvanceUntilAsync(Task.WhenAll(writes), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(1), mustComplete: true);
        Check.Sequence(["RanToCompletion", "RanToCompletion", "RanToCompletion", "RanToCompletion"], writes.Select(w => w.Status.ToString()), "BK-49: writes wait during the stop and go on after it; none fails.");
        Check.Equal(
            (await RawRowsAsync()).Count - (2 * RowsPerRemark), (int)result.Snapshot.Items.Single(i => i.Name == Table).Count,
            "The snapshot holds the two writes from before the stop, and not the two that waited.");
    }

    [StorageFact]
    [Trait("Rule", "BK-50")]
    public async Task With_mode_Always_writes_are_stopped_before_the_first_pass()
    {
        Env.TrackFlow();
        var host = BackupHost(o => Stop(o, BackupQuiesceMode.Always));
        var writer = BackupHost(o => Stop(o, BackupQuiesceMode.Always));
        await Newsroom.ArrangeAsync(host, Time);
        var writes = WriteAfterEveryRead(host, writer);

        var result = await RunWithClockAsync(host);

        Check.Equal(
            (BackupStatus.Succeeded, SnapshotConsistency.Consistent, 2, true), (result.Status, result.Snapshot!.Consistency, result.Statistics.Passes, result.Snapshot.Quiesced),
            $"BK-50: with the stop from the start, two passes are enough although an instance keeps writing ({Show(result)}).");
        await Env.AdvanceUntilAsync(Task.WhenAll(writes), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(1), mustComplete: true);
        Check.Sequence(["RanToCompletion", "RanToCompletion"], writes.Select(w => w.Status.ToString()), "The writes that waited go on after the stop.");
    }

    [StorageFact]
    [Trait("Rule", "BK-52")]
    public async Task A_capture_that_does_not_fit_the_window_goes_on_while_the_app_writes()
    {
        Env.TrackFlow();
        var host = BackupHost(o =>
        {
            Stop(o, BackupQuiesceMode.Always);
            o.Quiesce.MaxDuration = TimeSpan.FromMinutes(1);
        });
        await Newsroom.ArrangeAsync(host, Time);

        // Every pass takes 40 seconds: the second cannot end within the minute.
        host.Fake.RunAfter(
            c => ReadsTable(c, Table),
            () =>
            {
                Time.Advance(TimeSpan.FromSeconds(40));
                return Task.CompletedTask;
            },
            times: 100);

        var result = await RunWithClockAsync(host);

        Check.Equal(
            (BackupStatus.SucceededWithWarnings, SnapshotConsistency.Consistent, false), (result.Status, result.Snapshot!.Consistency, result.Snapshot.Quiesced),
            $"BK-52, BK-53: the stop was given up, and two equal passes still prove a consistent snapshot ({Show(result)}).");
        Check.Sequence([BackupWarningCode.QuiesceWindowExceeded], result.Warnings.Select(w => w.Code), "BK-52: the run tells that the stop was not enough.");
        Assert.True(result.Statistics.WriteStop <= TimeSpan.FromMinutes(1), $"BK-51: the stop lasted {result.Statistics.WriteStop}, never longer than MaxDuration.");
        Check.Null(await GateRowAsync(), "The stop is withdrawn.");
    }

    [StorageFact]
    [Trait("Rule", "BK-51")]
    public async Task Writes_go_on_at_the_end_of_the_window_when_the_run_died()
    {
        Env.TrackFlow();
        var host = BackupHost(o => Stop(o, BackupQuiesceMode.Always));
        var writer = BackupHost(o => Stop(o, BackupQuiesceMode.Always));
        var setup = await Newsroom.ArrangeAsync(host, Time);
        host.Fake.CrashBefore(c => ReadsTable(c, Table));

        var run = Backups(host).RunAsync();
        await Env.AdvanceUntilAsync(run, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5), mustComplete: true);
        await Check.ThrowsAsync<SimulatedCrashException>(() => run.WithinAsync("The stop begins 30 seconds after it was announced; the clock went on for a minute."), "The process of the backup died during the first pass.");
        Assert.True(await IsStoppedAsync(), "The run could not withdraw its stop.");

        var write = writer.Store<Remark>().AddAsync(new Remark("acme", "during", "1", "x"));
        var blobWrite = writer.Store<Article>().AddAsync(new Article("acme", "long") { Title = "t", Body = Newsroom.Long("b", 40_000) });
        var upload = writer.UploadAsync("uploaded during the stop");
        await Env.AdvanceAsync(TimeSpan.FromMinutes(4), TimeSpan.FromSeconds(20));
        Check.Sequence([false, false, false], [write.IsCompleted, blobWrite.IsCompleted, upload.IsCompleted], "BK-49: writes of rows, of long texts and of files wait while the stop lasts.");

        // What must go on during the stop goes on.
        Check.Equal(setup.First, await writer.Store<Article>().In("acme").GetAsync("1").WithinAsync("BK-51: reads are never stopped."), "A read during the stop.");
        Check.Equal(1L, await writer.Counters.AddAsync(new CounterKey("visits", "acme")).WithinAsync("BK-51: counters are not stopped."), "A counter during the stop.");
        await using (await writer.Locks.AcquireAsync("job").WithinAsync("BK-51: locks are not stopped, or their holders would lose them."))
        {
        }

        await Env.AdvanceUntilAsync(Task.WhenAll(write, blobWrite, upload), TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(5), mustComplete: true);
        Check.Sequence(["RanToCompletion", "RanToCompletion", "RanToCompletion"], new Task[] { write, blobWrite, upload }.Select(t => t.Status.ToString()), "BK-51: at the end of MaxDuration writes go on, whatever happened to the run.");
    }

    [StorageFact]
    [Trait("Rule", "BK-53")]
    public async Task An_instance_that_ignores_the_stop_makes_a_snapshot_fuzzy_but_never_wrongly_consistent()
    {
        Env.TrackFlow();
        var host = BackupHost(o => Stop(o, BackupQuiesceMode.Always));
        var deaf = Host(s => s.AddNewsroom(Table));
        await Newsroom.ArrangeAsync(host, Time);
        var writes = 0;
        host.Fake.RunAfter(c => ReadsTable(c, Table), () => deaf.Store<Remark>().AddAsync(new Remark("acme", $"w{writes++}", "1", "x")), times: 100);

        var result = await RunWithClockAsync(host);

        Check.Equal((SnapshotConsistency.Fuzzy, false), (result.Snapshot!.Consistency, result.Snapshot.Quiesced), $"BK-53: the passes decide, not the stop ({Show(result)}).");
        Assert.Contains(result.Warnings, w => w.Code == BackupWarningCode.Fuzzy);
    }

    [StorageFact]
    [Trait("Rule", "BK-51")]
    public async Task An_instance_that_cannot_read_the_stop_writes_on()
    {
        var writer = BackupHost(o => Stop(o, BackupQuiesceMode.Always));
        writer.Fake.FailBefore(c => c.Kind == CallKind.Get && c.Target == StateTable, new IOException("no answer"), times: 100);

        await writer.Store<Remark>().AddAsync(new Remark("acme", "r1", "1", "x")).WithinAsync("BK-51: a failure to look for a stop must not stop the app.");
    }
}
