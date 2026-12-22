using System.Linq.Expressions;

namespace Bfs.Seed.Storage.ImplementationTests;

/// <summary>A DateTime in a condition means the same instant as a stored one (Q-2, M-3).</summary>
public sealed class DateTimeTests
{
    public sealed record Event(string Pk, DateTime At)
    {
        public DateTime Plain { get; init; }
        public DateTime? Maybe { get; init; }
        public DateTime Indexed { get; init; }
        public DateTime Falling { get; init; }
        public DateTimeOffset Offset { get; init; }
        public string Text { get; init; } = "abc";
    }

    private static void Configure(IServiceCollection services, string table) => services.AddStore<Event>(table, b => b
        .Partition(e => e.Pk).Key(e => e.At).Index(e => e.Indexed).Index(e => e.Falling, descending: true));

    private static readonly DateTime Start = new(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);

    private static DateTime Utc(DateTime time) => time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : DateTime.SpecifyKind(time, DateTimeKind.Utc);

    [Fact]
    public Task Fake() => CheckAsync(new Env(s => Configure(s, "events")));

    [Fact]
    public Task Azurite() => CheckAsync(Env.OnAzurite(s => Configure(s, "events" + Guid.NewGuid().ToString("N")[..10]), AzuriteTests.ConnectionString()));

    private static async Task CheckAsync(Env env)
    {
        await using var cleanup = env;
        var events = env.Store<Event>();
        var all = new List<Event>();
        for (var hour = -6; hour <= 6; hour++)
        {
            var time = Start.AddHours(hour);
            all.Add(new Event("p", time) { Plain = time, Maybe = hour % 4 == 1 ? null : time, Indexed = time, Falling = time, Offset = time });
            await events.AddAsync(all[^1] with { At = time.ToLocalTime(), Plain = time.ToLocalTime() });
        }

        foreach (var value in new[] { Start, Start.ToLocalTime(), DateTime.SpecifyKind(Start, DateTimeKind.Unspecified) })
        {
            var utc = Utc(value);
            DateTime? nullable = value;
            DateTime[] list = [value, value.AddHours(2), value.AddHours(40)];
            DateTime?[] maybeList = [value, null];
            DateTimeOffset[] offsets = [new(utc)];
            (Expression<Func<Event, bool>> Condition, Func<Event, bool> Meaning)[] conditions =
            [
                (e => e.At == value, e => e.At == utc), (e => e.At != value, e => e.At != utc), (e => e.At > value, e => e.At > utc), (e => value >= e.At, e => e.At <= utc),
                (e => list.Contains(e.At), e => e.At == utc || e.At == utc.AddHours(2)),
                (e => e.Plain == value, e => e.Plain == utc), (e => e.Plain != value, e => e.Plain != utc), (e => e.Plain < value, e => e.Plain < utc), (e => !(e.Plain < value), e => e.Plain >= utc),
                (e => list.Contains(e.Plain), e => e.Plain == utc || e.Plain == utc.AddHours(2)), (e => !list.Contains(e.Plain), e => e.Plain != utc && e.Plain != utc.AddHours(2)),
                (e => e.Plain == value || e.Plain > value.AddHours(3), e => e.Plain == utc || e.Plain > utc.AddHours(3)),
                (e => e.Maybe == value, e => e.Maybe == utc), (e => e.Maybe != nullable, e => e.Maybe != utc), (e => e.Maybe > nullable, e => e.Maybe > utc),
                (e => e.Maybe!.Value <= value && e.Maybe.HasValue, e => e.Maybe <= utc), (e => maybeList.Contains(e.Maybe), e => e.Maybe is null || e.Maybe == utc),
                (e => e.Indexed == value, e => e.Indexed == utc), (e => e.Indexed >= value, e => e.Indexed >= utc), (e => e.Indexed != value, e => e.Indexed != utc),
                (e => list.Contains(e.Indexed), e => e.Indexed == utc || e.Indexed == utc.AddHours(2)),
                (e => e.Falling < value, e => e.Falling < utc), (e => e.Falling == value, e => e.Falling == utc),
                (e => e.Offset == value, e => e.Offset == utc), (e => e.Offset > value, e => e.Offset > utc), (e => e.Offset <= nullable, e => e.Offset <= utc), (e => offsets.Contains(e.Offset), e => e.Offset == utc),
                (e => e.Plain > value && e.Text.Contains("b"), e => e.Plain > utc),
            ];
            foreach (var (condition, meaning) in conditions)
            {
                var expected = all.Where(meaning).Select(e => e.At).ToList();
                Assert.NotEmpty(expected);
                var query = events.In("p").Query().Where(condition).AllowClientEvaluation();
                var name = $"{condition} {value.Kind}";
                Assert.True(expected.SequenceEqual((await query.ToListAsync()).Select(e => e.Value.At)), name);
                Assert.True(expected.SequenceEqual((await events.QueryAllPartitions().AllowScan().Where(condition).AllowClientEvaluation().ToListAsync()).Select(e => e.Value.At)), name);
                Assert.True(expected.AsEnumerable().Reverse().SequenceEqual((await query.OrderByDescending(e => e.Falling).ToListAsync()).Select(e => e.Value.At)), name);
            }
        }
    }

    [Fact]
    public async Task Cursors_fit_the_same_instant_of_any_kind()
    {
        var env = new Env(s => Configure(s, "events"));
        for (var hour = 0; hour < 9; hour++)
            await env.Store<Event>().AddAsync(new Event("p", Start.AddHours(hour)) { Plain = Start.AddHours(hour), Indexed = Start.AddHours(hour), Falling = Start, Offset = Start });
        DateTime[] same = [Start, Start.ToLocalTime(), DateTime.SpecifyKind(Start, DateTimeKind.Unspecified)];
        foreach (var query in new Func<DateTime, IStoreQuery<Event>>[]
        {
            t => env.Store<Event>().In("p").Query().Where(e => e.At > t), t => env.Store<Event>().In("p").Query().Where(e => e.Plain > t),
            t => env.Store<Event>().In("p").Query().Where(e => e.Indexed > t).OrderBy(e => e.Indexed), t => env.Store<Event>().In("p").Query().Where(e => e.Offset >= t && e.At != t),
        })
        {
            foreach (var first in same)
            {
                var cursor = (await query(first).PageAsync(3)).Cursor;
                foreach (var second in same)
                    Assert.Equal([4, 5, 6], (await query(second).PageAsync(3, cursor)).Items.Select(i => (int)(i.Value.At - Start).TotalHours));
                await Assert.ThrowsAsync<ArgumentException>(() => query(first.AddTicks(1)).PageAsync(3, cursor));
            }
        }
    }
}
