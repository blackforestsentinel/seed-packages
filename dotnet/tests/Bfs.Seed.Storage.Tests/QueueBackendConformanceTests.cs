using System.Text;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// What <see cref="IQueueBackend"/> promises (SPEC J-1). Runs against the fake and against <see cref="AzureQueueBackend"/>
/// on Azurite, with the host of the queue (<see cref="QueueDriver"/>) of each: it proves that both behave alike, so that
/// the other tests may trust the fake.
/// </summary>
[Trait("Area", "Jobs")]
public abstract class QueueBackendConformanceTests(StorageEnvironment environment) : StorageTest(environment)
{
    private IQueueBackend? backend;

    protected IQueueBackend Backend => backend ??= Env.Connect().Queues!;

    protected string Queue => Env.Queue;

    protected QueueDriver Trigger => Env.QueueHost;

    /// <summary>When the only message of the queue expires; null: never.</summary>
    protected abstract Task<DateTimeOffset?> ExpiryAsync(string queue);

    public static TheoryData<string> Texts =>
    [
        "plain",
        "{\"job\":\"äöü 😀\",\"n\":1}",
        "<xml a='1'>&amp; &lt;</xml>",
        "line\r\nbreak\ttab",
        "  spaces  ",
        "+/=",
        "\u0001\u001f control",
    ];

    [StorageTheory, MemberData(nameof(Texts))]
    [Trait("Rule", "J-1")]
    public async Task A_message_arrives_with_exactly_its_text(string text)
    {
        var id = await Backend.SendAsync(Queue, text, null, null);

        var received = Check.NotNull(await Trigger.ReceiveAsync(Queue), "Without a delay the message is visible at once.");

        Check.Equal(id, received.Id, "The id SendAsync returned.");
        Check.Equal(text, received.Text, "The trigger receives exactly the text.");
        Check.Equal(1L, received.DequeueCount, "First delivery.");
    }

    [StorageFact]
    [Trait("Rule", "J-1")]
    public async Task Every_message_has_an_id_of_its_own()
    {
        string[] ids = [await Backend.SendAsync(Queue, "a", null, null), await Backend.SendAsync(Queue, "a", null, null), await Backend.SendAsync(Queue, "b", null, null)];

        var received = new List<ReceivedMessage>();
        while (await Trigger.ReceiveAsync(Queue) is { } message)
        {
            received.Add(message);
        }

        Check.Equal(3, ids.Distinct().Count(), "Three sends, three ids.");
        Check.Sequence(ids.Order(StringComparer.Ordinal), received.Select(m => m.Id).Order(StringComparer.Ordinal), "Received messages.");
        Check.Sequence(["a", "a", "b"], received.Select(m => m.Text).Order(StringComparer.Ordinal), "Texts.");
    }

    [StorageFact]
    [Trait("Rule", "J-1")]
    public async Task A_delay_hides_the_message_until_it_is_over()
    {
        await Backend.SendAsync(Queue, "later", TimeSpan.FromSeconds(2), null);

        Check.Null(await Trigger.ReceiveAsync(Queue), "The message is invisible during its delay.");
        Check.Equal(1, await Trigger.CountAsync(Queue), "But it is in the queue.");
        Assert.True(await Trigger.WaitForMessageAsync(Queue), "After the delay the message becomes visible.");
        Check.Equal("later", (await Trigger.ReceiveAsync(Queue))?.Text, "The delayed message.");
    }

    [StorageFact]
    [Trait("Rule", "J-1")]
    public async Task A_message_released_by_the_host_is_delivered_again_with_a_higher_dequeue_count()
    {
        await Backend.SendAsync(Queue, "again", null, null);

        var first = Check.NotNull(await Trigger.ReceiveAsync(Queue), "First delivery.");
        Check.Null(await Trigger.ReceiveAsync(Queue), "A received message is hidden while it is processed.");
        await Trigger.ReleaseAsync(first);
        var second = Check.NotNull(await Trigger.ReceiveAsync(Queue), "Second delivery.");
        await Trigger.DeleteAsync(second);

        Check.Equal(2L, second.DequeueCount, "Dequeue count of the second delivery.");
        Check.Equal(0, await Trigger.CountAsync(Queue), "The deleted message is gone.");
    }

    [StorageFact]
    [Trait("Rule", "J-1")]
    public async Task Messages_up_to_64_KiB_after_Base64_are_accepted_and_larger_ones_are_not()
    {
        var ascii = new string('a', 48 * 1024);
        var umlauts = new string('ä', 24 * 1024);

        await Backend.SendAsync(Queue, ascii, null, null);
        await Backend.SendAsync(Queue, umlauts, null, null);
        Assert.NotNull(await Check.Capture(() => Backend.SendAsync(Queue, ascii + "a", null, null)));
        Assert.NotNull(await Check.Capture(() => Backend.SendAsync(Queue, umlauts + "a", null, null)));

        var received = new List<string>();
        while (await Trigger.ReceiveAsync(Queue) is { } message)
        {
            received.Add(message.Text);
        }

        Check.Equal(2, received.Count, "48 KiB of UTF-8 are 64 KiB after Base64: accepted; one byte more is not.");
        Assert.Contains(ascii, received);
        Assert.Contains(umlauts, received);
    }

    [StorageFact]
    [Trait("Rule", "J-1")]
    public async Task Delays_of_0_to_7_days_are_accepted()
    {
        await Backend.SendAsync(Queue, "now", TimeSpan.Zero, null);
        await Backend.SendAsync(Queue, "in a week", TimeSpan.FromDays(7), null);
        Assert.NotNull(await Check.Capture(() => Backend.SendAsync(Queue, "too late", TimeSpan.FromDays(7) + TimeSpan.FromSeconds(1), null)));
        Assert.NotNull(await Check.Capture(() => Backend.SendAsync(Queue, "negative", TimeSpan.FromSeconds(-1), null)));

        Check.Equal(2, await Trigger.CountAsync(Queue), "Delays of 0 and 7 days are accepted, longer and negative ones are not.");
        Check.Equal("now", (await Trigger.ReceiveAsync(Queue))?.Text, "A delay of zero is visible at once.");
    }

    [StorageTheory]
    [InlineData("ab")]
    [InlineData("Abc")]
    [InlineData("a--b")]
    [InlineData("-ab")]
    [InlineData("ab-")]
    [InlineData("a_b")]
    [InlineData("abc\n")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [Trait("Rule", "J-2")]
    public async Task Invalid_queue_names_are_rejected(string name) =>
        Assert.NotNull(await Check.Capture(() => Backend.SendAsync(name, "x", null, null)));

    [StorageFact]
    [Trait("Rule", "B-7")]
    public async Task A_cancelled_token_cancels_the_send()
    {
        await Check.ThrowsAsync<OperationCanceledException>(() => Backend.SendAsync(Queue, "x", null, null, new CancellationToken(true)), "The token is cancelled.");

        Check.Equal(0, await Trigger.CountAsync(Queue), "Nothing is sent.");
    }

    [StorageFact]
    [Trait("Rule", "J-1")]
    public async Task A_time_to_live_of_null_never_expires()
    {
        await Backend.SendAsync(Queue, "forever", null, null);

        Check.Null(await ExpiryAsync(Queue), "A time to live of null means never, not the default of the queue (7 days).");
    }
}

public sealed class QueueBackendConformanceTests_Fake() : QueueBackendConformanceTests(new FakeEnvironment())
{
    private FakeQueues Queues => ((FakeEnvironment)Env).QueueStorage;

    protected override Task<DateTimeOffset?> ExpiryAsync(string queue) => Task.FromResult(Assert.Single(Queues.Messages(queue)).ExpiresAt);

    [StorageFact]
    [Trait("Rule", "J-1")]
    public async Task Delay_and_time_to_live_count_on_the_clock_of_the_test()
    {
        var sent = Time.GetUtcNow();
        await Backend.SendAsync(Queue, "x", TimeSpan.FromMinutes(5), TimeSpan.FromHours(1));

        var message = Assert.Single(Queues.Messages(Queue));
        Check.Equal((sent, sent.AddMinutes(5), (DateTimeOffset?)sent.AddHours(1)), (message.InsertedAt, message.VisibleFrom, message.ExpiresAt), "Inserted, visible from and expiry.");
        Time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromTicks(1));
        Check.Null(await Trigger.ReceiveAsync(Queue), "A tick before the end of the delay.");
        Time.Advance(TimeSpan.FromTicks(1));
        var received = Check.NotNull(await Trigger.ReceiveAsync(Queue), "At the end of the delay.");
        await Trigger.ReleaseAsync(received);
        Time.Advance(TimeSpan.FromMinutes(55));
        Check.Null(await Trigger.ReceiveAsync(Queue), "After its time to live the message is gone.");
        Check.Equal(0, await Trigger.CountAsync(Queue), "Expired messages are not counted.");
    }

    [StorageFact]
    [Trait("Rule", "J-1")]
    public async Task A_delay_not_shorter_than_the_time_to_live_and_a_time_to_live_of_zero_are_rejected()
    {
        await Check.ThrowsAsync<BackendRejectedException>(() => Backend.SendAsync(Queue, "x", TimeSpan.FromHours(1), TimeSpan.FromHours(1)), "The message would expire when it becomes visible.");
        await Check.ThrowsAsync<BackendRejectedException>(() => Backend.SendAsync(Queue, "x", null, TimeSpan.Zero), "A time to live of zero.");
        Check.Equal(0, await Trigger.CountAsync(Queue), "Nothing is sent.");
    }

    [StorageFact]
    [Trait("Rule", "J-4")]
    public async Task Fractions_of_a_second_are_rejected_so_that_a_library_that_does_not_round_is_noticed()
    {
        await Check.ThrowsAsync<BackendRejectedException>(() => Backend.SendAsync(Queue, "x", TimeSpan.FromSeconds(1.5), null), "A delay of 1.5 seconds: the service takes whole seconds.");
        await Check.ThrowsAsync<BackendRejectedException>(() => Backend.SendAsync(Queue, "x", null, TimeSpan.FromSeconds(60).Add(TimeSpan.FromTicks(1))), "A time to live of a minute and a tick.");
        await Check.ThrowsAsync<BackendRejectedException>(() => Backend.SendAsync(Queue, "x", TimeSpan.FromMilliseconds(1), TimeSpan.FromHours(1)), "A delay of a millisecond.");
        Check.Equal(0, await Trigger.CountAsync(Queue), "Nothing is sent.");

        await Backend.SendAsync(Queue, "x", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        Check.Equal(1, await Trigger.CountAsync(Queue), "Whole seconds are taken.");
    }

    [StorageFact]
    [Trait("Rule", "J-1")]
    public async Task Sends_are_logged_and_faults_can_be_injected()
    {
        var connection = Env.Connect();
        var queues = connection.Queues!;
        var log = connection.Fake!;
        var error = new InvalidDataException("injected");
        log.FailBefore(c => c.Kind == CallKind.QueueSend, error);
        // A trigger counts the calls that reach its phase; the first send fails before it takes effect, so the second is the first to take effect.
        log.FailAfter(c => c.Kind == CallKind.QueueSend, error);

        Assert.Same(error, await Check.ThrowsAsync<InvalidDataException>(() => queues.SendAsync(Queue, "failed", null, null), "Failure before sending."));
        Assert.Same(error, await Check.ThrowsAsync<InvalidDataException>(() => queues.SendAsync(Queue, "lost answer", TimeSpan.FromSeconds(1), TimeSpan.FromDays(1)), "Lost answer."));

        Check.Sequence(["lost answer"], Queues.Messages(Queue).Select(m => m.Text), "Only the message whose answer was lost is sent.");
        var calls = log.Calls;
        Check.Equal(2, calls.Count, "Both sends are logged.");
        Check.Equal((CallKind.QueueSend, Queue, "lost answer", (TimeSpan?)TimeSpan.FromSeconds(1), (TimeSpan?)TimeSpan.FromDays(1), true), (calls[1].Kind, calls[1].Target, calls[1].Message, calls[1].Delay, calls[1].TimeToLive, calls[1].TookEffect), "The second call in the log.");
        Assert.False(calls[0].TookEffect, "The first send did not take effect.");
    }
}

[Trait("Backend", "Azurite")]
public sealed class QueueBackendConformanceTests_Azurite() : QueueBackendConformanceTests(new AzuriteEnvironment())
{
    protected override async Task<DateTimeOffset?> ExpiryAsync(string queue)
    {
        var message = Assert.Single((await AzureQueueDriver.RawClient(queue).PeekMessagesAsync(10)).Value);
        return message.ExpiresOn is { Year: >= 9999 } ? null : message.ExpiresOn;
    }

    [StorageTheory, MemberData(nameof(Texts))]
    [Trait("Rule", "J-1")]
    public async Task The_stored_message_is_the_Base64_of_the_text_as_the_Functions_trigger_expects(string text)
    {
        await Backend.SendAsync(Queue, text, null, null);

        var stored = Assert.Single((await AzureQueueDriver.RawClient(Queue).PeekMessagesAsync(10)).Value);

        Check.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes(text)), stored.Body.ToString(), "The message as stored, read without decoding.");
    }

    [StorageFact]
    [Trait("Rule", "J-1")]
    public async Task The_delay_is_the_visibility_timeout_and_a_time_to_live_is_kept()
    {
        await Backend.SendAsync(Queue, "x", TimeSpan.FromMinutes(10), TimeSpan.FromHours(1));
        var raw = AzureQueueDriver.RawClient(Queue);

        Check.Equal(0, (await raw.PeekMessagesAsync(10)).Value.Length, "A delayed message is invisible.");
        Check.Equal(1, (await raw.GetPropertiesAsync()).Value.ApproximateMessagesCount, "But it is in the queue.");
        await Backend.SendAsync(Queue, "y", null, TimeSpan.FromHours(1));
        var visible = Assert.Single((await raw.PeekMessagesAsync(10)).Value);
        var lifetime = visible.ExpiresOn!.Value - visible.InsertedOn!.Value;
        Assert.True((lifetime - TimeSpan.FromHours(1)).Duration() < TimeSpan.FromSeconds(5), $"A time to live of one hour; the message lives {lifetime}.");
    }
}
