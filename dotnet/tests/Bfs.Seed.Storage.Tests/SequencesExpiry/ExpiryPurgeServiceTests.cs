using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Bfs.Seed.Storage.Tests.SequencesExpiry;

/// <summary>SPEC E-8: the hosted service that purges expired records. Time is the fake clock; only the wait for the background task is real.</summary>
[Trait("Area", "Expiry")]
public sealed class ExpiryPurgeServiceTests() : FakeStorageTest
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    private TimerCounter? timers;

    private TestHost Instance(Action<IServiceCollection>? more = null)
    {
        // Both the library and the service get the wrapper, so that a test knows when the service has armed its wait.
        timers = new TimerCounter(Time, Interval);
        return Host(timers, services =>
        {
            services.AddStore<Session>(Table, Session.Declare);
            more?.Invoke(services);
        });
    }

    private static IHostedService[] Hosted(TestHost host) => [.. host.Services.GetServices<IHostedService>()];

    private async Task<int> RecordsAsync() => (await RawRowsAsync()).Count(r => r.PartitionKey == "ann" && !r.RowKey.StartsWith('~'));

    private async Task AddExpiredAsync(params string[] ids)
    {
        var writer = Host<Session>(Session.Declare);
        foreach (var id in ids)
        {
            await writer.Store<Session>().AddAsync(new Session("ann", id, Time.GetUtcNow() + Hour));
        }
    }

    /// <summary>Waits, with the clock standing still, until the condition holds; fails after ten seconds of real time.</summary>
    private static async Task WithinAsync(Func<Task<bool>> condition, string because)
    {
        var begun = System.Diagnostics.Stopwatch.GetTimestamp();
        while (!await condition())
        {
            Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(begun) < TimeSpan.FromSeconds(10), $"{because} Not so after ten seconds of real time, with the clock of the TimeProvider standing still.");
            await Task.Delay(2);
        }
    }

    private Task TimerArmedAsync(int count) => WithinAsync(() => Task.FromResult(timers!.Armed >= count), $"The service has not armed its wait number {count} (armed: {timers!.Armed}).");

    private Task NoRecordsAsync(string because) => WithinAsync(async () => await RecordsAsync() == 0, because);

    [StorageFact]
    [Trait("Rule", "E-8")]
    public async Task The_service_purges_one_interval_after_the_start_and_then_again_each_interval()
    {
        Env.TrackFlow();
        await AddExpiredAsync("a");
        Time.Advance(Hour);
        var host = Instance(s => s.AddExpiryPurge(Interval));

        await host.StartAsync();
        Check.Equal(1, await RecordsAsync(), "The start purges nothing.");
        await TimerArmedAsync(1);

        Time.Advance(Interval - TimeSpan.FromTicks(1));
        await Env.SettleAsync();
        Check.Equal(1, await RecordsAsync(), "One tick before the interval nothing happens.");

        Time.Advance(TimeSpan.FromTicks(1));
        await NoRecordsAsync("The first interval purges.");
        await TimerArmedAsync(2);

        await AddExpiredAsync("b");
        Time.Advance(Hour);
        await TimerArmedAsync(3);
        Time.Advance(Interval);
        await NoRecordsAsync("A later interval purges again.");
    }

    [StorageFact]
    [Trait("Rule", "E-8")]
    public async Task A_failing_purge_does_not_end_the_service_and_the_next_interval_tries_again()
    {
        await AddExpiredAsync("a");
        Time.Advance(Hour);
        var host = Instance(s => s.AddExpiryPurge(Interval));
        host.Fake.FailBefore(c => c.IsRecordWrite && c.Operations.Any(o => o.Kind == RowOperationKind.Delete && o.RowKey == "a"), new InvalidDataException("injected"));

        await host.StartAsync();
        await TimerArmedAsync(1);
        Time.Advance(Interval);
        await TimerArmedAsync(2);
        Check.Equal(1, await RecordsAsync(), "The first purge failed; the service waits for the next interval.");

        Time.Advance(Interval);
        await NoRecordsAsync("The purge after the failed one removes the record.");
    }

    [StorageFact]
    [Trait("Rule", "E-8")]
    public async Task Stopping_the_host_ends_the_service_cleanly()
    {
        Env.TrackFlow();
        var host = Instance(s => s.AddExpiryPurge(Interval));
        await host.StartAsync();
        await TimerArmedAsync(1);
        var service = Hosted(host).Single();

        await service.StopAsync(CancellationToken.None);

        await AddExpiredAsync("a");
        Time.Advance(Hour);
        await Env.SettleAsync();
        Check.Equal(1, await RecordsAsync(), "A stopped service purges nothing.");
        Assert.True(((BackgroundService)service).ExecuteTask?.IsCompletedSuccessfully ?? false, "It ended without a fault or cancellation.");
    }

    [StorageFact]
    [Trait("Rule", "E-8")]
    public async Task Calling_it_twice_keeps_one_service_with_the_last_interval()
    {
        var host = Instance(s => s.AddExpiryPurge(TimeSpan.FromDays(1)).AddExpiryPurge(Interval));

        Check.Equal(1, Hosted(host).Count(h => h is BackgroundService), "One service.");

        await AddExpiredAsync("a");
        Time.Advance(Hour);
        await host.StartAsync();
        await TimerArmedAsync(1);
        Time.Advance(Interval);
        await NoRecordsAsync("The last interval counts, not the first of a day.");
    }

    [StorageFact]
    [Trait("Rule", "E-8")]
    public async Task Nothing_purges_unless_the_app_opts_in()
    {
        Env.TrackFlow();
        var host = Instance();
        Check.Equal(0, Hosted(host).Length, "No hosted service is registered.");

        await AddExpiredAsync("a");
        Time.Advance(Hour);
        await host.StartAsync();
        Time.Advance(TimeSpan.FromDays(2));
        await Env.SettleAsync();
        Check.Equal(0, timers!.Armed, "Nothing waits for an interval.");
        Check.Equal(1, await RecordsAsync(), "The record stays until PurgeAsync is called.");
    }

    [StorageFact]
    [Trait("Rule", "E-8")]
    public async Task Without_an_expiring_store_the_service_has_nothing_to_do_and_keeps_running()
    {
        var host = Host(timers = new TimerCounter(Time, Interval), services => services.AddExpiryPurge(Interval));
        await host.StartAsync();
        await TimerArmedAsync(1);

        Time.Advance(Interval);
        await TimerArmedAsync(2);

        Assert.False(((BackgroundService)Hosted(host).Single()).ExecuteTask!.IsCompleted, "Still running after a purge that had nothing to do.");
    }

    [StorageTheory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(31 * 24 * 3600)]
    [Trait("Rule", "E-8")]
    public void An_interval_that_is_not_positive_or_longer_than_30_days_is_refused(int seconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddExpiryPurge(TimeSpan.FromSeconds(seconds)));
    }

    [StorageFact]
    [Trait("Rule", "E-8")]
    public void The_bounds_of_the_interval_are_accepted()
    {
        var services = new ServiceCollection().AddExpiryPurge(TimeSpan.FromTicks(1)).AddExpiryPurge(TimeSpan.FromDays(30));
        Check.Equal(1, services.Count(d => d.ServiceType == typeof(IHostedService)), "One service.");
        Assert.Throws<ArgumentNullException>(() => ((IServiceCollection)null!).AddExpiryPurge(Interval));
    }
}

/// <summary>A clock that counts the timers armed for one due time, so that a test knows when a background wait has begun.</summary>
internal sealed class TimerCounter(TimeProvider inner, TimeSpan watched) : TimeProvider
{
    private int armed;

    /// <summary>Timers created so far with the watched due time.</summary>
    public int Armed => Volatile.Read(ref armed);

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override long GetTimestamp() => inner.GetTimestamp();

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = inner.CreateTimer(callback, state, dueTime, period);
        if (dueTime == watched)
            Interlocked.Increment(ref armed);
        return timer;
    }
}
