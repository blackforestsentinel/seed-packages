using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.SequencesExpiry;

/// <summary>What the handlers of one app instance were called for, and what they do.</summary>
public sealed class PurgeLog
{
    private readonly Lock gate = new();
    private readonly List<Session> records = [];
    private readonly HashSet<object> scopes = [];

    /// <summary>Runs in the handler, after it noted the record.</summary>
    public Func<Session, CancellationToken, Task> Action { get; set; } = (_, _) => Task.CompletedTask;

    public IReadOnlyList<Session> Records
    {
        get
        {
            lock (gate)
            {
                return [.. records];
            }
        }
    }

    public IEnumerable<string> Ids => Records.Select(r => r.Id);

    public int Scopes => scopes.Count;

    public Task RunAsync(Session record, object scope, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            records.Add(record);
            scopes.Add(scope);
        }

        return Action(record, cancellationToken);
    }
}

/// <summary>One per service scope.</summary>
public sealed class ScopeMark : IDisposable
{
    public bool IsDisposed { get; private set; }

    public void Dispose() => IsDisposed = true;
}

public sealed class SessionHandler(PurgeLog log, ScopeMark mark) : IExpiryHandler<Session>
{
    public async Task BeforePurgeAsync(Session record, CancellationToken cancellationToken)
    {
        await log.RunAsync(record, mark, cancellationToken);
        Assert.False(mark.IsDisposed, "The scope lives as long as the handler runs.");
    }
}

public sealed class OtherSessionHandler : IExpiryHandler<Session>
{
    public Task BeforePurgeAsync(Session record, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class DatedHandler : IExpiryHandler<Dated>
{
    public Task BeforePurgeAsync(Dated record, CancellationToken cancellationToken) => Task.CompletedTask;
}

public static class ExpiryHandlerRegistration
{
    public static IServiceCollection AddLogged(this IServiceCollection services, PurgeLog log) =>
        services.AddSingleton(log).AddScoped<ScopeMark>().AddExpiryHandler<Session, SessionHandler>();
}

/// <summary>SPEC E-9: what runs before an expired record is deleted.</summary>
[Trait("Area", "Expiry")]
[Trait("Rule", "E-9")]
public abstract class ExpiryHandlerTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private readonly PurgeLog log = new();

    private TestHost App => field ??= Host(s => s.AddLogged(log).AddStore<Session>(Table, Session.Declare));

    private IStore<Session> Store => App.Store<Session>();

    private DateTimeOffset In(TimeSpan time) => Time.GetUtcNow() + time;

    private static Session Create(string id, DateTimeOffset? expiresAt) => new("ann", id, expiresAt) { Token = "tok-" + id, Slot = "slot-" + id, Tag = "t" };

    private async Task<bool> IsStoredAsync(string id) => await Raw.GetRowAsync(Table, "ann", id) is not null;

    [StorageFact]
    public async Task The_handler_gets_every_expired_record_as_a_whole_before_it_is_deleted_and_no_other()
    {
        var first = Create("s1", In(Hour)) with { Body = new string('b', 40_000) + "é", Avatar = await App.UploadAsync("pic") };
        var second = Create("s2", In(Hour));
        await Store.AddAsync(first);
        await Store.AddAsync(second);
        await Store.AddAsync(Create("later", In(2 * Hour)));
        await Store.AddAsync(Create("never", null));
        await Store.AddAsync(Create("deleted", In(Hour)));
        await Store.In("ann").DeleteAsync("deleted");
        log.Action = async (record, _) => Assert.True(await IsStoredAsync(record.Id), $"{record.Id} is still stored while its handler runs.");

        Time.Advance(Hour - TimeSpan.FromTicks(1));
        Check.Equal(0, await App.PurgeAsync(), "One tick before nothing has expired.");
        Check.Equal(0, log.Records.Count, "The handler never runs for a live record, nor for one the app deletes itself.");
        Time.Advance(TimeSpan.FromTicks(1));
        Check.Equal(2, await App.PurgeAsync(), "Two have expired.");

        Check.Sequence([first, second], log.Records.OrderBy(r => r.Id, StringComparer.Ordinal), "The whole records, long value and file included.");
        Check.Equal(2, log.Scopes, "Each in a scope of its own.");
        Assert.False(await IsStoredAsync("s1") || await IsStoredAsync("s2"), "Afterwards they are deleted.");
        Check.Equal(0, await App.PurgeAsync(), "Nothing is left.");
        Check.Equal(2, log.Records.Count, "No call for a record that is gone.");
    }

    [StorageTheory]
    [InlineData("AddAsync")]
    [InlineData("UpsertAsync")]
    [InlineData("ModifyAsync")]
    [InlineData("DeleteAsync")]
    [InlineData("a unique value")]
    [InlineData("a global unique value")]
    [InlineData("a unit of work")]
    [InlineData("a large unit of work")]
    [Trait("Rule", "E-3")]
    [Trait("Rule", "U-12")]
    public async Task A_write_that_removes_an_expired_record_runs_the_handler_and_fails_without_a_trace_if_that_throws(string write)
    {
        var host = Host(s => s.AddLogged(log).AddStore<Session>(Table, b =>
        {
            Session.Declare(b);
            if (write == "a large unit of work")
                b.LargeUnitsOfWork();
        }));
        var store = host.Store<Session>();
        var ann = store.In("ann");
        var old = Create("s1", In(Hour)) with { Body = new string('b', 40_000) };
        await store.AddAsync(old);
        Time.Advance(Hour);
        var fresh = Create("s1", null) with { Tag = "new" };
        Func<Task> run = write switch
        {
            "AddAsync" => () => store.AddAsync(fresh),
            "UpsertAsync" => () => store.UpsertAsync(fresh),
            "ModifyAsync" => () => ann.ModifyAsync("s1", s => s),
            "DeleteAsync" => () => ann.DeleteAsync("s1"),
            "a unique value" => () => store.AddAsync(Create("s2", null) with { Slot = "slot-s1" }),
            "a global unique value" => () => store.AddAsync(new Session("bob", "s2", null) { Token = "tok-s1" }),
            "a unit of work" => () => ann.BeginUnitOfWork().Add(fresh).Add(Create("s3", null)).CommitAsync(),
            _ => () =>
            {
                var unit = ann.BeginUnitOfWork().Add(fresh);
                for (var i = 0; i < 60; i++)
                    unit.Add(Create($"x{i}", null));
                return unit.CommitAsync();
            },
        };

        async Task<List<string>> SnapshotAsync() => [.. (await RawRowsAsync())
            .Where(r => !r.PartitionKey.StartsWith("~x(", StringComparison.Ordinal) && !r.PartitionKey.StartsWith("~u(", StringComparison.Ordinal) && r.RowKey is not ("~wg" or "~wj"))
            .Select(r => $"{r.PartitionKey}/{r.RowKey} {r.ETag}")];
        var before = await SnapshotAsync();
        var error = new InvalidDataException("not now");
        log.Action = (_, _) => throw error;
        Check.Equal(error, await Check.Capture(run), $"{write} fails with the exception of the handler.");
        Check.Sequence(before, await SnapshotAsync(), "Nothing has changed.");

        // No lock is held while the handler runs: it may write to the same partition.
        log.Action = async (_, token) => await store.UpsertAsync(Create("note", null), token);
        await run();

        Check.Sequence([old, old], log.Records, "The handler got the expired record both times.");
        Check.NotNull(await ann.GetAsync("note"), "What the handler wrote.");
        var now = await ann.GetAsync("s1");
        Check.Equal(write is "AddAsync" or "UpsertAsync" or "a unit of work" or "a large unit of work" ? "new" : null, now?.Value.Tag, "The record afterwards.");
    }

    [StorageFact]
    [Trait("Rule", "E-5")]
    public async Task A_handler_that_throws_keeps_its_record_but_not_the_others_and_the_next_purge_tries_again()
    {
        foreach (var id in new[] { "s1", "s2", "s3" })
            await Store.AddAsync(Create(id, In(Hour)));
        Time.Advance(Hour);
        log.Action = (record, _) => record.Id == "s2" ? throw new InvalidDataException("s2") : Task.CompletedTask;

        Check.Equal("s2", (await Check.ThrowsAsync<InvalidDataException>(() => App.PurgeAsync(), "The first failure at the end.")).Message, "The failure.");
        Assert.True(await IsStoredAsync("s2"), "s2 stays.");
        Assert.False(await IsStoredAsync("s1") || await IsStoredAsync("s3"), "The others are purged.");
        Check.Null(await Store.In("ann").GetAsync("s2"), "It stays invisible.");

        Time.Advance(Hour);
        log.Action = (_, _) => Task.CompletedTask;
        Check.Equal(1, await App.PurgeAsync(), "The next purge.");
        Check.Sequence(["s1", "s2", "s2", "s3"], log.Ids.Order(StringComparer.Ordinal), "The handler ran again for s2 only.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is left.");
    }

    [StorageFact]
    public async Task A_conflict_in_the_writes_of_a_handler_is_a_failure_and_never_the_outcome_of_the_write()
    {
        await Store.AddAsync(Create("s1", In(Hour)));
        await Store.AddAsync(Create("taken", null));
        Time.Advance(Hour);

        log.Action = (_, _) => throw new ConcurrencyException("t", "p", "r", deleted: true);
        var exception = await Check.ThrowsAsync<InvalidOperationException>(() => Store.In("ann").ModifyAsync("s1", s => s), "Not null, as for a record that is gone.");
        Assert.IsType<ConcurrencyException>(exception.InnerException);
        await Check.ThrowsAsync<InvalidOperationException>(() => App.PurgeAsync(), "A purge does not take it for a record that has changed.");

        log.Action = async (_, token) => await Store.AddAsync(Create("taken", null), token);
        exception = await Check.ThrowsAsync<InvalidOperationException>(() => Store.AddAsync(Create("s1", null)), "Not a DuplicateKeyException.");
        Assert.IsType<DuplicateKeyException>(exception.InnerException);
        Assert.True(await IsStoredAsync("s1"), "The record stays.");
    }

    [StorageFact]
    public async Task A_handler_that_writes_to_its_own_record_fails_instead_of_running_without_end()
    {
        await Store.AddAsync(Create("s1", In(Hour)));
        Time.Advance(Hour);
        log.Action = async (_, token) => await Store.In("ann").DeleteAsync("s1", cancellationToken: token);

        var exception = await Check.ThrowsAsync<InvalidOperationException>(() => App.PurgeAsync(), "The handler deletes its record itself.");

        Check.Contains("SessionHandler", exception.Message, "The message names the handler.");
        Check.Equal(1, log.Records.Count, "It ran once.");
    }

    [StorageFact]
    [Trait("Rule", "B-7")]
    public async Task Cancellation_passes_through_the_handler_and_the_record_stays()
    {
        await Store.AddAsync(Create("s1", In(Hour)));
        Time.Advance(Hour);
        using var source = new CancellationTokenSource();
        log.Action = async (_, token) =>
        {
            await source.CancelAsync();
            token.ThrowIfCancellationRequested();
        };
        await Check.ThrowsAsync<OperationCanceledException>(() => App.Expired().PurgeAsync(source.Token), "The purge.");
        Assert.True(await IsStoredAsync("s1"), "The record stays.");

        using var second = new CancellationTokenSource();
        log.Action = (_, _) => second.CancelAsync();
        await Check.ThrowsAsync<OperationCanceledException>(() => Store.AddAsync(Create("s1", null), second.Token), "A write whose handler ignores the token.");
        Assert.True(await IsStoredAsync("s1"), "The record stays.");
    }

    [Fact]
    public void One_handler_per_registered_expiring_type_whatever_the_order()
    {
        void Use(Action<IServiceCollection> register) => _ = Host(register).Store<Session>();

        Use(s => s.AddLogged(log).AddStore<Session>(Table, Session.Declare));
        Use(s => s.AddStore<Session>(Table, Session.Declare).AddLogged(log));
        var twice = Check.Throws<StoreConfigurationException>(
            () => Use(s => s.AddLogged(log).AddStore<Session>(Table, Session.Declare).AddExpiryHandler<Session, OtherSessionHandler>()), "A second handler.");
        Check.Contains("OtherSessionHandler", twice.Message, "It names both.");
        Check.Contains(" SessionHandler", twice.Message, "It names both.");
        Check.Throws<StoreConfigurationException>(() => Use(s => s.AddStore<Session>(Table, Session.Declare).AddExpiryHandler<Dated, DatedHandler>()), "A type that is not registered.");
        Check.Throws<StoreConfigurationException>(() => Use(s => s.AddStore<Session>(Table, Session.DeclareForever).AddLogged(log)), "A type that does not expire.");
    }
}

public sealed class ExpiryHandlerTests_Fake() : ExpiryHandlerTests(new FakeEnvironment());

[Trait("Backend", "InMemory")]
public sealed class ExpiryHandlerTests_InMemory() : ExpiryHandlerTests(new InMemoryEnvironment());

[Trait("Category", "Azurite")]
public sealed class ExpiryHandlerTests_Azurite() : ExpiryHandlerTests(new AzuriteEnvironment());
