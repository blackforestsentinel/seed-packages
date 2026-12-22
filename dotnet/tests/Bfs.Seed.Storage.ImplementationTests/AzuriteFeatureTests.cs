using System.Text;
using Azure.Storage.Queues;
using Bfs.Seed.Storage;
using Microsoft.Extensions.Options;

namespace Bfs.Seed.Storage.ImplementationTests;

/// <summary>Locks, counters and jobs on Azurite; see <see cref="AzuriteTests"/> for how to run them.</summary>
public sealed class AzuriteFeatureTests : IAsyncDisposable
{
    private static string NewName(string prefix) => prefix + Guid.NewGuid().ToString("N")[..12];

    private readonly string queue = "q" + Guid.NewGuid().ToString("N")[..12];
    private readonly string plain = NewName("plain");
    private readonly (string, string, string, string) tables = (NewName("locks"), NewName("counters"), NewName("failed"), NewName("mig"));
    private readonly JobLog log = new();
    private readonly string connectionString;
    private readonly Env env;

    public AzuriteFeatureTests()
    {
        connectionString = AzuriteTests.ConnectionString();
        env = Env.OnAzurite(s =>
        {
            s.AddSingleton(log);
            s.AddStore<Plain>(plain, b => b.Partition(p => p.Pk).Key(p => p.Id));
            s.AddJobQueue(queue, q => q.Job<SendMail>("send-mail"));
            s.AddJobHandler<SendMail, MailHandler>();
            s.Configure<SentinelStorageOptions>(o => (o.LocksTable, o.CountersTable, o.FailedJobsTable, o.MigrationsTable) = tables);
        }, connectionString);
    }

    private QueueClient Raw() => new(connectionString, queue, new QueueClientOptions { MessageEncoding = QueueMessageEncoding.None });

    private QueueClient Decoding() => new(connectionString, queue, new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 });

    [Fact]
    public async Task Locks_with_the_longest_names()
    {
        string[] names = [new string('x', 400), string.Concat(Enumerable.Repeat("\ud83d\ude00", 200)), "a/b\\c#d?e\u0001", new string('ü', 400)];
        foreach (var name in names)
        {
            var handle = await env.Locks.TryAcquireAsync(name);
            Assert.NotNull(handle);
            Assert.Null(await env.Another().Locks.TryAcquireAsync(name));
            await handle.RenewAsync();
            await handle.DisposeAsync();
            var next = (await env.Locks.TryAcquireAsync(name))!;
            Assert.Equal(2, next.FencingToken);
            await next.DisposeAsync();
            Assert.Equal(OnceResult.Ran, await env.Locks.RunOnceAsync(name, _ => Task.CompletedTask));
            Assert.Equal(OnceResult.AlreadyDone, await env.Locks.RunOnceAsync(name, _ => Task.CompletedTask));
        }

        var winners = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => env.Another().Locks.TryAcquireAsync("race")));
        Assert.Single(winners, w => w is not null);
    }

    [Fact]
    public async Task Counters_with_the_longest_keys_and_contention()
    {
        var key = new CounterKey(new string('ü', 100), string.Concat(Enumerable.Repeat("\ud83d\ude00", 200)), CounterWindow.Day);
        Assert.Equal(3, await env.Counters.AddAsync(key, 3, null, string.Concat(Enumerable.Repeat("\ud83d\ude00", 50))));
        Assert.Equal(3, await env.Counters.AddAsync(key, 3, null, string.Concat(Enumerable.Repeat("\ud83d\ude00", 50))));
        Assert.True((await env.Counters.TryAddAsync(key, 2, 5, new string('o', 100))).Accepted);
        Assert.Equal([0L, 5], (await env.Counters.GetHistoryAsync(key, env.Time.GetUtcNow().AddDays(-1), env.Time.GetUtcNow().AddHours(1))).Select(v => v.Value));

        var busy = new CounterKey("busy", "s", CounterWindow.Minute);
        await Task.WhenAll(Enumerable.Range(0, 15).Select(_ => env.Another().Counters.AddAsync(busy)));
        Assert.Equal(15, await env.Counters.GetAsync(busy));
        var limited = await Task.WhenAll(Enumerable.Range(0, 15).Select(_ => env.Another().Counters.TryAddAsync(busy with { Scope = "l" }, 1, 4)));
        Assert.Equal(4, limited.Count(l => l.Accepted));

        env.Time.Advance(TimeSpan.FromDays(3));
        Assert.Equal(1, await env.Counters.PurgeAsync(key.Name, env.Time.GetUtcNow()));
        Assert.Equal(0, await env.Counters.GetAsync(key, env.Time.GetUtcNow().AddDays(-3)));
    }

    [Fact]
    public async Task Queue_backend_encodes_base64_and_never_expires()
    {
        var backend = env.Services.GetRequiredService<IQueueBackend>();
        Assert.IsType<AzureQueueBackend>(backend);
        var text = "{\"ü\":\"\ud83d\ude00\"}";
        await backend.SendAsync(queue, text, null, null);
        var raw = (await Raw().PeekMessageAsync()).Value;
        Assert.Equal(text, Encoding.UTF8.GetString(Convert.FromBase64String(raw.Body.ToString())));
        var received = (await Decoding().ReceiveMessageAsync()).Value;
        Assert.Equal(text, received.Body.ToString());
        Assert.True(received.ExpiresOn > DateTimeOffset.UtcNow.AddYears(100));
        await Decoding().DeleteMessageAsync(received.MessageId, received.PopReceipt);

        await backend.SendAsync(queue, "later", TimeSpan.FromMinutes(5), TimeSpan.FromHours(1));
        Assert.Null((await Decoding().ReceiveMessageAsync()).Value);
    }

    [Fact]
    public async Task Jobs_end_to_end()
    {
        var id = await env.Jobs.EnqueueAsync(new SendMail("a@x"));
        await env.Store<Plain>().In("p").BeginUnitOfWork().Add(new Plain("p", "1")).Enqueue(new SendMail("b@x")).CommitAsync();
        var client = Decoding();
        var outcomes = new List<JobOutcome>();
        foreach (var message in (await client.ReceiveMessagesAsync(32)).Value)
        {
            outcomes.Add(await env.Dispatcher.DispatchAsync(message));
            await client.DeleteMessageAsync(message.MessageId, message.PopReceipt);
        }

        Assert.Equal([JobOutcome.Completed, JobOutcome.Completed], outcomes);
        Assert.Equal(["a@x", "b@x"], log.Handled.Select(h => ((SendMail)h.Job).To).Order());
        Assert.Equal(id, log.Handled.Single(h => ((SendMail)h.Job).To == "a@x").Context.JobId);
        Assert.Single(await env.Store<Plain>().In("p").Query().ToListAsync());

        // The check message waits for OutboxCheckDelay; the row is gone already.
        var tables = new SeedStorageClients(Options.Create(new SeedStorageOptions { ConnectionString = connectionString }));
        var rows = (await tables.GetTableAsync(plain)).Query<Azure.Data.Tables.TableEntity>().ToList();
        Assert.Single(rows);

        // Failed jobs and retries.
        log.Behaviour = (_, _, _) => throw new PermanentJobException("no");
        var permanent = "{\"$sentinel\":\"job\",\"queue\":\"" + queue + "\",\"kind\":\"send-mail\",\"jobId\":\"" + new string('j', 100)
            + "\",\"attempt\":1,\"enqueuedAt\":\"2026-12-17T12:00:00+00:00\",\"job\":{\"to\":\"c\"}}";
        Assert.Equal(JobOutcome.Failed, await env.Dispatcher.DispatchAsync(permanent, 1));
        env.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(JobOutcome.Failed, await env.Dispatcher.DispatchAsync(new string('?', 50_000), 1));
        var page = await env.FailedJobs.ListAsync(1);
        Assert.Equal(FailureReason.Unreadable, page.Items[0].Reason);
        var second = await env.Another().FailedJobs.ListAsync(5, page.Cursor);
        Assert.Equal(FailureReason.Permanent, Assert.Single(second.Items).Reason);
        Assert.True(await env.FailedJobs.RetryAsync(second.Items[0].Id));
        Assert.Equal(1, await env.FailedJobs.PurgeAsync(env.Time.GetUtcNow()));
    }

    /// <summary>Deletes what the test created in Azurite.</summary>
    public ValueTask DisposeAsync() => env.DisposeAsync();
}
