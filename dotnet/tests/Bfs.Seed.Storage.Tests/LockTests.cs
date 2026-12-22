using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// SPEC L: locks across instances. Every instance is a service provider of its own on the same storage and clock; the
/// clock stands still unless the test advances it. An instance with a clock of its own that stands still plays a
/// holder that hangs or died: it never renews.
/// </summary>
[Trait("Area", "Locks")]
public abstract class LockTests(StorageEnvironment environment) : StorageTest(environment)
{
    protected static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    protected const string Name = "nightly-report";

    protected DateTimeOffset Now => Time.GetUtcNow();

    /// <summary>An app instance with a lease of one minute.</summary>
    protected TestHost Instance(Action<SentinelStorageOptions>? configure = null) => Host(_ => { }, Options(configure));

    /// <summary>An instance whose clock stands still at the current time: it never renews, like a hung or dead process.</summary>
    protected TestHost Frozen() => Host(new FakeTimeProvider(Now), _ => { }, Options(null));

    protected static Action<SentinelStorageOptions> Options(Action<SentinelStorageOptions>? configure) => o =>
    {
        o.LockLease = Lease;
        o.LockWait = TimeSpan.FromSeconds(30);
        configure?.Invoke(o);
    };

    protected Task AdvanceAsync(TimeSpan total, TimeSpan? step = null) => Env.AdvanceAsync(total, step ?? TimeSpan.FromSeconds(5));

    protected Task AdvanceUntilAsync(Task task, TimeSpan max, bool mustComplete = false) =>
        Env.AdvanceUntilAsync(task, max, TimeSpan.FromSeconds(1), mustComplete);

    protected static bool IsLost(ILockHandle handle) => handle.Lost.IsCancellationRequested;

    // L-1

    public static TheoryData<string> Names => new()
    {
        "a/b\\c#d?e",
        "line\nbreak\t\u0001\u007f",
        "Größe 😀 ü",
        " ",
        "~",
        "%2F",
        "it's \"quoted\" | ~ %",
        new string('x', 400),
    };

    [StorageTheory, MemberData(nameof(Names))]
    [Trait("Rule", "L-1")]
    public async Task Any_name_of_1_to_400_characters_works(string name)
    {
        var (a, b) = (Instance(), Instance());

        var held = Check.NotNull(await a.Locks.TryAcquireAsync(name), $"The free lock {Show(name)} must be taken.");

        Check.Equal(name, held.Name, "Name of the handle.");
        Check.Null(await b.Locks.TryAcquireAsync(name), $"Another instance must not get {Show(name)} while it is held.");
        await held.DisposeAsync();
        await using var next = Check.NotNull(await b.Locks.TryAcquireAsync(name), $"After the release {Show(name)} is free at once (L-6).");
    }

    [StorageTheory]
    [InlineData("a", "A")]
    [InlineData("a/b", "a%2Fb")]
    [InlineData("a/b", "a_b")]
    [InlineData("ab", "abc")]
    [InlineData("a b", "a  b")]
    [InlineData("x", "x ")]
    [Trait("Rule", "L-1")]
    public async Task Different_names_are_different_locks(string first, string second)
    {
        var (a, b) = (Instance(), Instance());

        await using var one = Check.NotNull(await a.Locks.TryAcquireAsync(first), $"The free lock {Show(first)}.");
        await using var two = await b.Locks.TryAcquireAsync(second);

        Assert.True(two is not null, $"{Show(first)} is held, but {Show(second)} is another name (case-sensitive, any characters) and free.");
        Check.Equal(1L, two.FencingToken, $"{Show(second)} is acquired for the first time (L-7).");
    }

    /// <summary>Names and ids of 400 characters that are long after any escaping.</summary>
    protected static readonly string[] LongNames =
    [
        new string('/', 400),
        string.Concat(Enumerable.Repeat("#?\\/", 100)),
        string.Concat(Enumerable.Repeat("😀", 200)),
        string.Concat(Enumerable.Repeat("\u0001ä", 200)),
        string.Concat(Enumerable.Repeat("%2F~", 100)),
    ];

    [StorageFact]
    [Trait("Rule", "L-1")]
    [Trait("Rule", "L-10")]
    public async Task The_longest_names_and_ids_work_with_keys_of_at_most_512_characters()
    {
        var (a, b) = (Instance(), Instance());
        foreach (var name in LongNames)
        {
            var held = Check.NotNull(await a.Locks.TryAcquireAsync(name), $"The free lock {Show(name)} must be taken.");
            Check.Null(await b.Locks.TryAcquireAsync(name), $"Another instance must not get {Show(name)} while it is held.");
            await held.DisposeAsync();
            Check.Equal(OnceResult.Ran, await a.Locks.RunOnceAsync(name, _ => Task.CompletedTask, TimeSpan.Zero), $"RunOnceAsync with the id {Show(name)}.");
            Check.Equal(OnceResult.AlreadyDone, await b.Locks.RunOnceAsync(name, _ => Task.CompletedTask, TimeSpan.Zero), $"RunOnceAsync with the id {Show(name)} again, in another instance.");
        }

        var rows = await RawRowsAsync(Env.LocksTable);
        Assert.True(rows.Count > 0, "Locks and marks are rows in LocksTable.");
        foreach (var row in rows)
        {
            Assert.True(row.PartitionKey.Length <= 512 && row.RowKey.Length <= 512, $"Every key the library writes for locks has at most 512 characters (L-1), also for names of 400 characters that need escaping; this row has a PartitionKey of {row.PartitionKey.Length} and a RowKey of {row.RowKey.Length} characters.");
        }
    }

    [StorageFact]
    [Trait("Rule", "L-1")]
    [Trait("Rule", "L-10")]
    public async Task Long_names_that_differ_in_one_character_are_different_locks_and_ids()
    {
        var (a, b) = (Instance(), Instance());
        var filler = string.Concat(Enumerable.Repeat("#/", 199));
        string[] names = [filler + "ab", filler + "ac", filler + "aB", "b" + filler + "a", filler + "a", "ab" + filler];
        var handles = new List<ILockHandle>();

        foreach (var name in names)
        {
            var handle = await (handles.Count % 2 == 0 ? a : b).Locks.TryAcquireAsync(name);
            Assert.True(handle is not null, $"{names.Length} names of 399 or 400 characters differ in a character at the start or the end; shortening them must keep them apart (L-1). Name {handles.Count + 1} was not free.");
            Check.Equal(1L, handle.FencingToken, $"Name {handles.Count + 1} is acquired for the first time (L-7).");
            handles.Add(handle);
        }

        var runs = 0;
        foreach (var name in names)
        {
            Check.Equal(OnceResult.Ran, await a.Locks.RunOnceAsync(name, _ => Task.FromResult(++runs), TimeSpan.Zero), $"Every one of these names is an id of its own; run {runs + 1}.");
        }

        Check.Equal(names.Length, runs, "Runs.");
        foreach (var handle in handles)
        {
            await handle.DisposeAsync();
        }
    }

    [StorageFact]
    [Trait("Rule", "L-1")]
    public async Task Invalid_names_and_ids_are_an_ArgumentException()
    {
        var locks = Instance().Locks;
        Func<CancellationToken, Task> once = _ => Task.CompletedTask;
        Func<ILockHandle, CancellationToken, Task> exclusive = (_, _) => Task.CompletedTask;

        foreach (var (name, what) in new[] { ((string)null!, "null"), ("", "empty"), (new string('x', 401), "401 characters") })
        {
            await Check.ThrowsAsync<ArgumentException>(() => locks.TryAcquireAsync(name), $"TryAcquireAsync with a name that is {what}.");
            await Check.ThrowsAsync<ArgumentException>(() => locks.AcquireAsync(name, TimeSpan.Zero), $"AcquireAsync with a name that is {what}.");
            await Check.ThrowsAsync<ArgumentException>(() => locks.RunExclusiveAsync(name, exclusive), $"RunExclusiveAsync with a name that is {what}.");
            await Check.ThrowsAsync<ArgumentException>(() => locks.RunOnceAsync(name, once, TimeSpan.Zero), $"RunOnceAsync with an id that is {what}.");
        }

        await using var longest = await locks.TryAcquireAsync(new string('x', 400));
        Assert.True(longest is not null, "A name of 400 characters is valid.");
        Check.Equal(OnceResult.Ran, await locks.RunOnceAsync(new string('x', 400), once, TimeSpan.Zero), "An id of 400 characters is valid.");
    }

    // L-2, L-3

    [StorageFact]
    [Trait("Rule", "L-2")]
    [Trait("Rule", "L-7")]
    public async Task A_held_lock_is_not_given_to_another_instance_nor_to_the_same_one()
    {
        var (a, b) = (Instance(), Instance());

        await using var held = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.");

        Check.Equal(Name, held.Name, "Name of the handle.");
        Check.Equal(1L, held.FencingToken, "The first acquisition of a name has the fencing token 1.");
        Assert.False(IsLost(held), "A new handle is not lost.");
        Assert.True(held.ExpiresAt > Now && held.ExpiresAt <= Now + Lease, $"ExpiresAt must be in the coming lease: now {Now:O}, lease {Lease}, ExpiresAt {held.ExpiresAt:O}.");
        Check.Null(await b.Locks.TryAcquireAsync(Name), "Another instance must get null while the lock is held.");
        Check.Null(await a.Locks.TryAcquireAsync(Name), "The same instance must get null too: locks are not reentrant.");
        Assert.False(IsLost(held), "A failed attempt of another must not disturb the holder.");
    }

    [StorageFact]
    [Trait("Rule", "L-2")]
    [Trait("Rule", "L-3")]
    [Trait("Rule", "L-5")]
    [Trait("Rule", "L-6")]
    public async Task A_holder_that_stopped_renewing_blocks_until_its_lease_runs_out_then_anybody_takes_over()
    {
        Env.TrackFlow();
        var hung = Check.NotNull(await Frozen().Locks.TryAcquireAsync(Name), "The lock is free.");
        var (b, c) = (Instance(), Instance());

        await AdvanceAsync(Lease - TimeSpan.FromSeconds(1));
        Check.Null(await b.Locks.TryAcquireAsync(Name), "The holder no longer renews, but its lease has a second to go.");
        await AdvanceAsync(TimeSpan.FromSeconds(2));
        await using var taken = await b.Locks.TryAcquireAsync(Name);

        Assert.True(taken is not null, "The lease of the holder has run out a second ago, so another instance must take the lock over.");
        Assert.True(taken.FencingToken > hung.FencingToken, $"The fencing token grows with a takeover (L-7): {hung.FencingToken}, then {taken.FencingToken}.");
        await Check.ThrowsAsync<LockLostException>(() => hung.RenewAsync(), "The lock of the hung holder was taken over, so its renewal finds the row changed (L-4, L-5).");
        Assert.True(await hung.LostSoonAsync(), "A renewal found the lock taken over, so Lost must be cancelled (L-5).");
        await Check.ThrowsAsync<LockLostException>(() => hung.RenewAsync(), "Once lost, a handle stays lost (L-5).");
        await hung.DisposeAsync();
        Check.Null(await c.Locks.TryAcquireAsync(Name), "Disposing the old handle must leave the lock of the new holder alone (L-6).");
        Assert.False(IsLost(taken), "The new holder still has the lock.");
        await taken.RenewAsync();
    }

    [StorageFact]
    [Trait("Rule", "L-3")]
    public async Task A_lock_is_held_while_the_time_is_before_ExpiresAt_and_free_from_then_on()
    {
        Env.TrackFlow();
        var hung = Check.NotNull(await Frozen().Locks.TryAcquireAsync(Name), "The lock is free.");
        Check.Equal(Now + Lease, hung.ExpiresAt, "ExpiresAt is a lease after the lock was taken.");
        var b = Instance();

        await AdvanceAsync(Lease - TimeSpan.FromSeconds(1));
        Check.Null(await b.Locks.TryAcquireAsync(Name), "A second before ExpiresAt the lock is held.");
        await AdvanceAsync(TimeSpan.FromSeconds(1));
        Check.Equal(hung.ExpiresAt, Now, "The time is ExpiresAt now.");
        await using var taken = await b.Locks.TryAcquireAsync(Name);

        Assert.True(taken is not null, "A lock is held while the time is before ExpiresAt (L-3); at ExpiresAt it has expired and another instance takes it.");
        Check.Equal(Now + Lease, taken.ExpiresAt, "ExpiresAt of the new holder.");
    }

    [StorageTheory]
    [InlineData("free")]
    [InlineData("released")]
    [InlineData("expired")]
    [Trait("Rule", "L-3")]
    public async Task Of_several_instances_trying_at_once_exactly_one_gets_the_lock(string state)
    {
        Env.TrackFlow();
        for (var round = 0; round < 3; round++)
        {
            var name = $"{Name}-{round}";
            switch (state)
            {
                case "released":
                    await (await Instance().Locks.TryAcquireAsync(name))!.DisposeAsync();
                    break;
                case "expired":
                    _ = await Frozen().Locks.TryAcquireAsync(name);
                    await AdvanceAsync(Lease + TimeSpan.FromSeconds(1));
                    break;
            }

            var instances = Enumerable.Range(0, 8).Select(_ => Instance()).ToArray();
            var handles = await Task.WhenAll(instances.Select(i => i.Locks.TryAcquireAsync(name)));

            Check.Equal(1, handles.Count(h => h is not null), $"Eight instances try to take a {state} lock at once (round {round + 1}).");
            foreach (var handle in handles.OfType<ILockHandle>())
            {
                await handle.DisposeAsync();
            }
        }
    }

    // L-4

    [StorageFact]
    [Trait("Rule", "L-4")]
    public async Task An_open_handle_renews_itself_on_the_timer()
    {
        Env.TrackFlow();
        var (a, b) = (Instance(), Instance());
        var held = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.");
        var first = held.ExpiresAt;

        await AdvanceAsync(Lease * 5);

        Assert.False(IsLost(held), "Five leases have passed with the handle open; it must have renewed itself and still hold the lock.");
        Assert.True(held.ExpiresAt > Now, $"ExpiresAt must move on with the renewals: now {Now:O}, ExpiresAt {held.ExpiresAt:O}, first {first:O}.");
        Check.Null(await b.Locks.TryAcquireAsync(Name), "The lock renewed itself, so another instance must not get it.");
        await held.DisposeAsync();
        await using var next = await b.Locks.TryAcquireAsync(Name);
        Assert.True(next is not null, "After the release the lock is free at once.");
        Assert.True(next.FencingToken > held.FencingToken, "Renewing does not change the order of fencing tokens.");
    }

    [StorageFact]
    [Trait("Rule", "L-4")]
    public async Task RenewAsync_extends_the_lock_at_once()
    {
        Env.TrackFlow();
        var a = Instance();
        await using var held = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.");
        var first = held.ExpiresAt;
        await AdvanceAsync(TimeSpan.FromSeconds(10));

        await held.RenewAsync();

        Assert.True(held.ExpiresAt > first, $"RenewAsync ten seconds later must extend the lock: ExpiresAt was {first:O}, is {held.ExpiresAt:O}.");
        Assert.False(IsLost(held), "A renewed handle is not lost.");
    }

    // L-5, L-6

    [StorageFact]
    [Trait("Rule", "L-5")]
    [Trait("Rule", "L-6")]
    public async Task Disposing_releases_at_once_cancels_Lost_and_can_be_repeated()
    {
        var (a, b, c) = (Instance(), Instance(), Instance());
        var held = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.");

        await held.DisposeAsync();

        Assert.True(IsLost(held), "Lost must be cancelled when the handle is disposed.");
        await Check.ThrowsAsync<LockLostException>(() => held.RenewAsync(), "RenewAsync after the release.");
        var next = Check.NotNull(await b.Locks.TryAcquireAsync(Name), "After the release the name is free at once.");
        await held.DisposeAsync();
        await held.DisposeAsync();
        Check.Null(await c.Locks.TryAcquireAsync(Name), "Disposing the old handle again must not release the lock of the new holder.");
        Assert.False(IsLost(next), "The new holder keeps the lock.");
        await next.DisposeAsync();
        await next.DisposeAsync();
    }

    [StorageFact]
    [Trait("Rule", "L-5")]
    public async Task RenewAsync_after_the_release_throws_LockLostException_with_the_name()
    {
        var held = Check.NotNull(await Instance().Locks.TryAcquireAsync(Name), "The lock is free.");
        await held.DisposeAsync();

        var exception = await Check.ThrowsAsync<LockLostException>(() => held.RenewAsync(), "The handle was released.");

        Check.Equal(Name, exception.Name, "Name of the exception.");
    }

    // L-7

    [StorageFact]
    [Trait("Rule", "L-7")]
    public async Task Fencing_tokens_grow_with_every_acquisition_also_after_release_expiry_and_takeover()
    {
        Env.TrackFlow();
        var (a, b) = (Instance(), Instance());
        var tokens = new List<long>();

        var first = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "First acquisition.");
        tokens.Add(first.FencingToken);
        await first.DisposeAsync();
        var second = Check.NotNull(await b.Locks.TryAcquireAsync(Name), "After the release.");
        tokens.Add(second.FencingToken);
        await second.DisposeAsync();
        var hung = Check.NotNull(await Frozen().Locks.TryAcquireAsync(Name), "By a holder that will not renew.");
        tokens.Add(hung.FencingToken);
        await AdvanceAsync(Lease + TimeSpan.FromSeconds(2));
        var takeover = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "After the lease of the hung holder ran out.");
        tokens.Add(takeover.FencingToken);
        await takeover.DisposeAsync();
        await AdvanceAsync(Lease * 2);
        var later = Check.NotNull(await b.Locks.TryAcquireAsync(Name), "Two leases after the last release.");
        tokens.Add(later.FencingToken);
        await later.DisposeAsync();

        Check.Equal(1L, tokens[0], "The first acquisition of a name has the fencing token 1.");
        Assert.True(tokens.Zip(tokens.Skip(1)).All(p => p.Second > p.First), $"Every acquisition must have a greater fencing token than the one before: {string.Join(", ", tokens)}.");
        await using var other = Check.NotNull(await a.Locks.TryAcquireAsync("another-name"), "Another name.");
        Check.Equal(1L, other.FencingToken, "Another name counts on its own and starts at 1.");
    }

    // L-8

    [StorageFact]
    [Trait("Rule", "L-8")]
    public async Task AcquireAsync_waits_until_the_holder_releases()
    {
        Env.TrackFlow();
        var (a, b) = (Instance(), Instance());
        var held = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.");

        var waiting = b.Locks.AcquireAsync(Name, TimeSpan.FromSeconds(30));
        await AdvanceUntilAsync(waiting, TimeSpan.FromSeconds(5));
        Assert.False(waiting.IsCompleted, $"The lock is held and the wait is 30 seconds; after 5 seconds AcquireAsync must still wait. {Clock.Outcome(waiting)}");
        await held.DisposeAsync();
        await AdvanceUntilAsync(waiting, TimeSpan.FromSeconds(4), mustComplete: true);

        Assert.True(waiting.IsCompleted, "The holder released the lock 4 seconds ago on the clock of the TimeProvider; AcquireAsync tries about every second and must have it.");
        await using var handle = await waiting;
        Assert.True(handle.FencingToken > held.FencingToken, "Fencing token of the waiting instance.");
        Assert.False(IsLost(handle), "The new handle holds the lock.");
    }

    [StorageFact]
    [Trait("Rule", "L-8")]
    [Trait("Rule", "L-3")]
    public async Task AcquireAsync_takes_over_a_lock_that_expires_while_it_waits()
    {
        Env.TrackFlow();
        _ = Check.NotNull(await Frozen().Locks.TryAcquireAsync(Name), "The lock is free.");

        var waiting = Instance().Locks.AcquireAsync(Name, TimeSpan.FromMinutes(5));
        await AdvanceUntilAsync(waiting, Lease - TimeSpan.FromSeconds(10));
        Assert.False(waiting.IsCompleted, $"The lease of the hung holder has 10 seconds to go. {Clock.Outcome(waiting)}");
        await AdvanceUntilAsync(waiting, TimeSpan.FromSeconds(15), mustComplete: true);

        Assert.True(waiting.IsCompleted, "The lease of the hung holder ran out 5 seconds ago on the clock of the TimeProvider, so the waiting instance must take the lock over.");
        await using var handle = await waiting;
        Assert.True(handle.FencingToken > 1, "Fencing token after a takeover.");
    }

    [StorageTheory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Rule", "L-8")]
    public async Task AcquireAsync_throws_LockUnavailableException_when_the_wait_is_over(bool defaultWait)
    {
        Env.TrackFlow();
        var a = Instance();
        await using var held = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.");
        var b = Instance(o => o.LockWait = TimeSpan.FromSeconds(defaultWait ? 10 : 60));

        var waiting = b.Locks.AcquireAsync(Name, defaultWait ? null : TimeSpan.FromSeconds(10));
        await AdvanceUntilAsync(waiting, TimeSpan.FromSeconds(8));
        Assert.False(waiting.IsCompleted, $"The wait is 10 seconds{(defaultWait ? " (LockWait)" : "")}; after 8 AcquireAsync must still wait. {Clock.Outcome(waiting)}");
        await AdvanceUntilAsync(waiting, TimeSpan.FromSeconds(5), mustComplete: true);

        Assert.True(waiting.IsCompleted, "13 seconds have passed on the clock of the TimeProvider, the wait is 10, and AcquireAsync has not given up.");
        var exception = await Check.ThrowsAsync<LockUnavailableException>(() => waiting, "The lock is still held after the wait.");
        Check.Equal(Name, exception.Name, "Name of the exception.");
        Assert.False(IsLost(held), "The holder is not disturbed.");
    }

    [StorageFact]
    [Trait("Rule", "L-8")]
    public async Task A_wait_of_zero_tries_once()
    {
        var (a, b) = (Instance(), Instance());
        await using var free = await a.Locks.AcquireAsync(Name, TimeSpan.Zero).WithinAsync("AcquireAsync with a wait of zero on a free lock.");
        Assert.False(IsLost(free), "The free lock is taken.");

        await Check.ThrowsAsync<LockUnavailableException>(() => b.Locks.AcquireAsync(Name, TimeSpan.Zero).WithinAsync("AcquireAsync with a wait of zero on a held lock."), "The lock is held and the wait is zero.");
    }

    [StorageFact]
    [Trait("Rule", "L-8")]
    public async Task Cancellation_stops_waiting()
    {
        Env.TrackFlow();
        var (a, b, c) = (Instance(), Instance(), Instance());
        await using var held = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.");
        using var cancellation = new CancellationTokenSource();

        var waiting = b.Locks.AcquireAsync(Name, TimeSpan.FromMinutes(1), cancellation.Token);
        await AdvanceUntilAsync(waiting, TimeSpan.FromSeconds(3));
        Assert.False(waiting.IsCompleted, $"AcquireAsync must still wait. {Clock.Outcome(waiting)}");
        await cancellation.CancelAsync();

        await Check.ThrowsAsync<OperationCanceledException>(() => waiting.WithinAsync("The token was cancelled while AcquireAsync waited."), "The token was cancelled while AcquireAsync waited.");
        await held.DisposeAsync();
        await using var next = await c.Locks.TryAcquireAsync(Name);
        Assert.True(next is not null, "The cancelled AcquireAsync must not have taken the lock.");
    }

    [StorageFact]
    [Trait("Rule", "B-7")]
    [Trait("Rule", "L-2")]
    public async Task A_cancelled_token_cancels_the_call_and_takes_no_lock()
    {
        var (a, b) = (Instance(), Instance());
        var cancelled = new CancellationToken(true);
        var runs = 0;

        await Check.ThrowsAsync<OperationCanceledException>(() => a.Locks.TryAcquireAsync(Name, cancelled), "TryAcquireAsync with a cancelled token.");
        await Check.ThrowsAsync<OperationCanceledException>(() => a.Locks.AcquireAsync(Name, TimeSpan.FromSeconds(30), cancelled).WithinAsync("AcquireAsync with a cancelled token."), "AcquireAsync with a cancelled token.");
        await Check.ThrowsAsync<OperationCanceledException>(() => a.Locks.RunExclusiveAsync(Name, (_, _) => Task.FromResult(++runs), TimeSpan.FromSeconds(30), cancelled).WithinAsync("RunExclusiveAsync with a cancelled token."), "RunExclusiveAsync with a cancelled token.");
        await Check.ThrowsAsync<OperationCanceledException>(() => a.Locks.RunOnceAsync(Name, _ => Task.FromResult(++runs), TimeSpan.FromSeconds(30), cancelled).WithinAsync("RunOnceAsync with a cancelled token."), "RunOnceAsync with a cancelled token.");

        Check.Equal(0, runs, "No work runs.");
        await using var free = await b.Locks.TryAcquireAsync(Name);
        Assert.True(free is not null, "The cancelled calls must not have taken the lock.");
        Check.Equal(OnceResult.Ran, await b.Locks.RunOnceAsync(Name, _ => Task.CompletedTask, TimeSpan.Zero).WithinAsync("The cancelled RunOnceAsync must not hold the lock of the id."), "The cancelled RunOnceAsync neither marked the id done nor holds its lock.");
    }

    // L-9

    [StorageFact]
    [Trait("Rule", "L-9")]
    public async Task RunExclusive_runs_the_work_once_while_holding_the_lock_and_releases_it()
    {
        var (a, b) = (Instance(), Instance());
        var runs = 0;
        ILockHandle? inside = null;

        var result = await a.Locks.RunExclusiveAsync(Name, async (handle, token) =>
        {
            runs++;
            inside = handle;
            Check.Null(await b.Locks.TryAcquireAsync(Name), "While the work runs, another instance must not get the lock.");
            Assert.False(token.IsCancellationRequested, "The token of the work is not cancelled while the lock is held.");
        });

        Assert.True(result, "The lock was free, so RunExclusiveAsync returns true.");
        Check.Equal(1, runs, "The work runs once.");
        Check.Equal(Name, inside?.Name, "The handle given to the work.");
        await using var after = await b.Locks.TryAcquireAsync(Name);
        Assert.True(after is not null, "After the work the lock is released.");
    }

    [StorageFact]
    [Trait("Rule", "L-9")]
    public async Task RunExclusive_returns_false_without_running_when_the_lock_is_held_and_waits_only_when_told()
    {
        Env.TrackFlow();
        var (a, b) = (Instance(), Instance());
        var held = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.");
        var runs = 0;
        Func<ILockHandle, CancellationToken, Task> work = (_, _) =>
        {
            runs++;
            return Task.CompletedTask;
        };

        Assert.False(await b.Locks.RunExclusiveAsync(Name, work).WithinAsync("RunExclusiveAsync without a wait on a held lock."), "The lock is held and there is no wait.");
        Check.Equal(0, runs, "The work must not run.");

        var waiting = b.Locks.RunExclusiveAsync(Name, work, TimeSpan.FromSeconds(30));
        await AdvanceUntilAsync(waiting, TimeSpan.FromSeconds(3));
        Assert.False(waiting.IsCompleted, $"With a wait of 30 seconds RunExclusiveAsync waits for the lock. {Clock.Outcome(waiting)}");
        await held.DisposeAsync();
        await AdvanceUntilAsync(waiting, TimeSpan.FromSeconds(4), mustComplete: true);

        Assert.True(waiting.IsCompleted && await waiting, $"The lock was released while RunExclusiveAsync waited; it must take it and run the work. {Clock.Outcome(waiting)}");
        Check.Equal(1, runs, "The work ran once.");
    }

    [StorageFact]
    [Trait("Rule", "L-9")]
    public async Task Exceptions_of_the_work_pass_through_and_the_lock_is_released()
    {
        var (a, b) = (Instance(), Instance());
        var error = new InvalidDataException("work failed");

        var exception = await Check.ThrowsAsync<InvalidDataException>(() => a.Locks.RunExclusiveAsync(Name, (_, _) => throw error), "The work throws.");

        Assert.Same(error, exception);
        await using var after = await b.Locks.TryAcquireAsync(Name);
        Assert.True(after is not null, "The lock must be released after the work threw.");
    }

    [StorageFact]
    [Trait("Rule", "L-9")]
    public async Task The_token_of_the_work_is_cancelled_with_that_of_the_caller()
    {
        var (a, b) = (Instance(), Instance());
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var running = a.Locks.RunExclusiveAsync(Name, async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }, cancellationToken: cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();

        await Check.ThrowsAsync<OperationCanceledException>(() => running.WithinAsync("The caller cancelled while the work waited on its token."), "The work ends with the cancellation of its token, which passes through.");
        await using var after = await b.Locks.TryAcquireAsync(Name);
        Assert.True(after is not null, "The lock must be released after the cancelled work.");
    }

    [StorageFact]
    [Trait("Rule", "L-2")]
    [Trait("Rule", "L-8")]
    [Trait("Rule", "L-9")]
    public async Task Instances_waiting_for_one_lock_run_their_work_one_after_another()
    {
        Env.TrackFlow();
        var running = 0;
        var most = 0;
        var done = 0;
        var instances = Enumerable.Range(0, 5).Select(_ => Instance()).ToArray();

        var runs = instances.Select(i => i.Locks.RunExclusiveAsync(Name, async (_, _) =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref most, now);
            await Task.Delay(5);
            Interlocked.Decrement(ref running);
            Interlocked.Increment(ref done);
        }, TimeSpan.FromMinutes(2))).ToArray();
        await AdvanceUntilAsync(Task.WhenAll(runs), TimeSpan.FromSeconds(60), mustComplete: true);

        Assert.True(runs.All(r => r.IsCompleted), $"Five instances wait up to two minutes each, every work takes moments; after a minute on the clock of the TimeProvider {runs.Count(r => !r.IsCompleted)} have not returned.");
        Assert.True((await Task.WhenAll(runs)).All(r => r), "Every instance gets the lock within its wait.");
        Check.Equal(5, done, "Every work ran once.");
        Check.Equal(1, most, "At most one work may run at a time.");
    }

    // L-10

    [StorageFact]
    [Trait("Rule", "L-10")]
    public async Task RunOnce_runs_the_work_once_per_id_across_instances()
    {
        var (a, b) = (Instance(), Instance());
        var runs = 0;
        Func<CancellationToken, Task> work = _ =>
        {
            runs++;
            return Task.CompletedTask;
        };

        Check.Equal(OnceResult.Ran, await a.Locks.RunOnceAsync("2026-12-18-backfill", work), "First call.");
        Check.Equal(OnceResult.AlreadyDone, await a.Locks.RunOnceAsync("2026-12-18-backfill", work), "Second call in the same instance.");
        Check.Equal(OnceResult.AlreadyDone, await b.Locks.RunOnceAsync("2026-12-18-backfill", work), "Call in another instance.");
        Check.Equal(1, runs, "The work ran once.");
        Check.Equal(OnceResult.Ran, await b.Locks.RunOnceAsync("2026-12-18-backfill-v2", work), "A new version of the id runs again.");
        Check.Equal(2, runs, "Runs of both ids.");
    }

    [StorageTheory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Rule", "L-10")]
    public async Task RunOnce_returns_Busy_when_another_instance_runs_it_beyond_the_wait(bool defaultWait)
    {
        Env.TrackFlow();
        var (a, c) = (Instance(), Instance());
        var b = Instance(o => o.LockWait = TimeSpan.FromSeconds(defaultWait ? 5 : 60));
        var (started, finish) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var first = a.Locks.RunOnceAsync("backfill", async _ =>
        {
            started.TrySetResult();
            await finish.Task;
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var ranInB = false;

        var second = b.Locks.RunOnceAsync("backfill", _ => Task.FromResult(ranInB = true), defaultWait ? null : TimeSpan.FromSeconds(5));
        await AdvanceUntilAsync(second, TimeSpan.FromSeconds(3));
        Assert.False(second.IsCompleted, $"The wait is 5 seconds{(defaultWait ? " (LockWait)" : "")}; after 3 RunOnceAsync must still wait for the other instance. {Clock.Outcome(second)}");
        await AdvanceUntilAsync(second, TimeSpan.FromSeconds(5), mustComplete: true);

        Assert.True(second.IsCompleted, "8 seconds have passed on the clock of the TimeProvider, the wait is 5.");
        Check.Equal(OnceResult.Busy, await second, "The other instance still runs the work.");
        Assert.False(ranInB, "The work must not run in the waiting instance.");
        finish.TrySetResult();
        Check.Equal(OnceResult.Ran, await first.WithinAsync("The first instance finishes its work."), "The first instance.");
        Check.Equal(OnceResult.AlreadyDone, await c.Locks.RunOnceAsync("backfill", _ => Task.CompletedTask, TimeSpan.Zero), "Afterwards the id is done.");
    }

    [StorageFact]
    [Trait("Rule", "L-10")]
    public async Task RunOnce_returns_AlreadyDone_when_the_other_instance_finishes_during_the_wait()
    {
        Env.TrackFlow();
        var (a, b) = (Instance(), Instance());
        var (started, finish) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var first = a.Locks.RunOnceAsync("backfill", async _ =>
        {
            started.TrySetResult();
            await finish.Task;
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var ranInB = false;

        var second = b.Locks.RunOnceAsync("backfill", _ => Task.FromResult(ranInB = true), TimeSpan.FromSeconds(30));
        await AdvanceUntilAsync(second, TimeSpan.FromSeconds(3));
        Assert.False(second.IsCompleted, $"The other instance runs the work, the wait is 30 seconds. {Clock.Outcome(second)}");
        finish.TrySetResult();
        Check.Equal(OnceResult.Ran, await first.WithinAsync("The first instance finishes its work."), "The first instance.");
        await AdvanceUntilAsync(second, TimeSpan.FromSeconds(5), mustComplete: true);

        Assert.True(second.IsCompleted, "The other instance finished 5 seconds ago on the clock of the TimeProvider; the waiting one must notice.");
        Check.Equal(OnceResult.AlreadyDone, await second, "The other instance finished during the wait.");
        Assert.False(ranInB, "The work must not run a second time.");
    }

    [StorageFact]
    [Trait("Rule", "L-10")]
    [Trait("Rule", "L-8")]
    public async Task Cancellation_stops_RunOnce_waiting_for_another_instance()
    {
        Env.TrackFlow();
        var (a, b) = (Instance(), Instance());
        var (started, finish) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var first = a.Locks.RunOnceAsync("backfill", async _ =>
        {
            started.TrySetResult();
            await finish.Task;
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var cancellation = new CancellationTokenSource();
        var ranInB = false;

        var second = b.Locks.RunOnceAsync("backfill", _ => Task.FromResult(ranInB = true), TimeSpan.FromMinutes(1), cancellation.Token);
        await AdvanceUntilAsync(second, TimeSpan.FromSeconds(3));
        Assert.False(second.IsCompleted, $"The other instance runs the work, the wait is a minute. {Clock.Outcome(second)}");
        await cancellation.CancelAsync();

        await Check.ThrowsAsync<OperationCanceledException>(() => second.WithinAsync("The token was cancelled while RunOnceAsync waited."), "RunOnceAsync waits as AcquireAsync does, so cancellation stops it with OperationCanceledException (L-8).");
        Assert.False(ranInB, "The work must not run in the cancelled call.");
        finish.TrySetResult();
        Check.Equal(OnceResult.Ran, await first.WithinAsync("The first instance finishes its work."), "The first instance is not disturbed.");
    }

    [StorageFact]
    [Trait("Rule", "L-10")]
    [Trait("Rule", "L-9")]
    public async Task The_token_of_a_run_once_work_is_cancelled_with_that_of_the_caller()
    {
        var (a, b) = (Instance(), Instance());
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var running = a.Locks.RunOnceAsync("backfill", async token =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }, cancellationToken: cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();

        await Check.ThrowsAsync<OperationCanceledException>(() => running.WithinAsync("The caller cancelled while the work waited on its token."), "The token of the work is as in L-9: cancelled with that of the caller; the cancellation of the work passes through.");
        var runs = 0;
        Check.Equal(OnceResult.Ran, await b.Locks.RunOnceAsync("backfill", _ => Task.FromResult(++runs), TimeSpan.Zero), "The cancelled run is not marked done and its lock is released, so the next call runs the work at once.");
    }

    [StorageFact]
    [Trait("Rule", "L-10")]
    public async Task A_failed_run_is_not_marked_done_and_the_next_call_runs_it_at_once()
    {
        var (a, b) = (Instance(), Instance());

        var error = new InvalidDataException("work failed");
        var failure = await Check.ThrowsAsync<InvalidDataException>(() => a.Locks.RunOnceAsync("backfill", _ => throw error), "The work throws.");
        Assert.Same(error, failure);

        var runs = 0;
        var result = await b.Locks.RunOnceAsync("backfill", _ => Task.FromResult(++runs), TimeSpan.Zero).WithinAsync("The lock of the failed run must be released.");
        Check.Equal(OnceResult.Ran, result, "The failed run is not marked done and its lock is released, so the next call runs the work at once, without waiting.");
        Check.Equal(1, runs, "Runs of the second call.");
    }

    [StorageFact]
    [Trait("Rule", "L-10")]
    public async Task Ids_and_lock_names_are_separate()
    {
        var (a, b) = (Instance(), Instance());
        bool? lockFree = null;

        Check.Equal(OnceResult.Ran, await a.Locks.RunOnceAsync("x", async _ =>
        {
            var handle = await b.Locks.TryAcquireAsync("x");
            lockFree = handle is not null;
            if (handle is not null)
            {
                await handle.DisposeAsync();
            }
        }), "RunOnceAsync of x.");
        Assert.True(lockFree, "While RunOnceAsync(\"x\") runs, the lock named x must be free.");

        await using var held = Check.NotNull(await a.Locks.TryAcquireAsync("y"), "The lock y is free.");
        Check.Equal(OnceResult.Ran, await b.Locks.RunOnceAsync("y", _ => Task.CompletedTask, TimeSpan.Zero).WithinAsync("The lock named y must not block the id y."), "RunOnceAsync of y while the lock y is held.");
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "L-10")]
    [Trait("Rule", "L-3")]
    public async Task A_holder_that_lost_the_lock_cannot_mark_the_run_done(bool takeoverCompletes)
    {
        Env.TrackFlow();
        var (started, finish) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var hung = Frozen().Locks.RunOnceAsync("backfill", async _ =>
        {
            started.TrySetResult();
            await finish.Task;
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await AdvanceAsync(Lease + TimeSpan.FromSeconds(2));
        var (takenStarted, takenFinish) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        var takeover = Instance().Locks.RunOnceAsync("backfill", async _ =>
        {
            takenStarted.TrySetResult();
            if (!await takenFinish.Task)
            {
                throw new InvalidDataException("second run failed");
            }
        }, TimeSpan.Zero);
        await takenStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        finish.TrySetResult();
        await Check.ThrowsAsync<LockLostException>(() => hung.WithinAsync("The work of the hung instance completes."), "The lock of the hung instance expired and was taken over before its work completed, so it cannot mark the id done.");

        takenFinish.TrySetResult(takeoverCompletes);
        var outcome = await Check.Capture(() => takeover.WithinAsync("The work of the instance that took over completes."));
        Assert.True(takeoverCompletes ? outcome is null : outcome is not null, $"The run of the instance that took over {(takeoverCompletes ? "completes" : "fails")}: {outcome}");
        var runs = 0;
        var third = await Instance().Locks.RunOnceAsync("backfill", _ => Task.FromResult(++runs), TimeSpan.Zero);
        Check.Equal(takeoverCompletes ? OnceResult.AlreadyDone : OnceResult.Ran, third, takeoverCompletes
            ? "The instance that took over completed the work, so the id is done."
            : "Neither run marked the id done: the first lost its lock, the second failed. So a third call must run the work.");
    }

    protected static string Show(string name) => name.Length > 40 ? $"'{name[..20]}...' ({name.Length} characters)" : $"'{name}'";

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}

public sealed class LockTests_Fake() : LockTests(new FakeEnvironment());

[Trait("Backend", "Azurite")]
public sealed class LockTests_Azurite() : LockTests(new AzuriteEnvironment());
