using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC J-2: declarations of queues and jobs are checked at registration. Needs no storage.</summary>
[Trait("Area", "Jobs")]
public sealed class JobRegistrationTests
{
    public static TheoryData<string> InvalidQueueNames => ["ab", new string('a', 64), "Jobs", "-abc", "abc-", "a--b", "a_b", "äbc", "", "a.b", "a b"];

    public static TheoryData<string> ValidQueueNames => ["abc", new string('a', 63), "a-b-c", "1abc", "abc1", "123", "jobs-2026"];

    // Letters are ASCII letters (J-2).
    public static TheoryData<string> InvalidKinds => ["", new string('k', 101), "a b", "a/b", "a:b", "a+b", "a\n", "\nab", "a,b", "a\"b", "größe", "naïve", "почта", "ｅｍａｉｌ", "e\u0301"];

    public static TheoryData<string> ValidKinds => ["x", "A-z_0.9", new string('k', 100), "send.email_v2"];

    [Theory, MemberData(nameof(InvalidQueueNames))]
    [Trait("Rule", "J-2")]
    public void An_invalid_queue_name_is_a_StoreConfigurationException(string name) =>
        Check.Throws<StoreConfigurationException>(() => Services().AddJobQueue(name, q => q.Job<Email>("email")), $"Queue name '{name}'.");

    [Theory, MemberData(nameof(ValidQueueNames))]
    [Trait("Rule", "J-2")]
    public void Valid_queue_names_are_accepted(string name) =>
        Services().AddJobQueue(name, q => q.Job<Email>("email"));

    [Theory, MemberData(nameof(InvalidKinds))]
    [Trait("Rule", "J-2")]
    public void An_invalid_kind_is_a_StoreConfigurationException(string kind) =>
        Check.Throws<StoreConfigurationException>(() => Services().AddJobQueue("jobs", q => q.Job<Email>(kind)), $"Kind '{kind}' ({kind.Length} characters).");

    [Theory, MemberData(nameof(ValidKinds))]
    [Trait("Rule", "J-2")]
    public void Valid_kinds_are_accepted(string kind) =>
        Services().AddJobQueue("jobs", q => q.Job<Email>(kind));

    [Fact]
    [Trait("Rule", "J-2")]
    public void A_kind_is_unique_within_its_queue_but_not_across_queues()
    {
        Check.Throws<StoreConfigurationException>(() => Services().AddJobQueue("jobs", q => q.Job<Email>("send").Job<Thumbnail>("send")), "Two types with one kind in a queue.");

        Services().AddJobQueue("jobs", q => q.Job<Email>("send")).AddJobQueue("other", q => q.Job<Thumbnail>("send"));
    }

    [Fact]
    [Trait("Rule", "J-2")]
    public void A_type_belongs_to_one_queue_and_is_declared_once()
    {
        Check.Throws<StoreConfigurationException>(() => Services().AddJobQueue("jobs", q => q.Job<Email>("email").Job<Email>("mail")), "A type declared twice in a queue.");
        Check.Throws<StoreConfigurationException>(() => Services().AddJobQueue("jobs", q => q.Job<Email>("email")).AddJobQueue("other", q => q.Job<Email>("email")), "A type declared in two queues.");
    }

    [Fact]
    [Trait("Rule", "J-2")]
    public void AddJobQueue_may_be_called_several_times_for_one_queue_and_the_declarations_add_up()
    {
        Services().AddJobQueue("jobs", q => q.Job<Email>("email")).AddJobQueue("other", q => q.Job<Bill>("bill")).AddJobQueue("jobs", q => q.Job<Thumbnail>("thumbnail")).AddJobQueue("jobs", q => q.Job<Payload>("payload"));

        Check.Throws<StoreConfigurationException>(() => Services().AddJobQueue("jobs", q => q.Job<Email>("send")).AddJobQueue("jobs", q => q.Job<Thumbnail>("send")), "A kind is unique within its queue, also across calls.");
        Check.Throws<StoreConfigurationException>(() => Services().AddJobQueue("jobs", q => q.Job<Email>("email")).AddJobQueue("jobs", q => q.Job<Email>("mail")), "A type is declared once, also across calls for one queue.");
        Check.Throws<StoreConfigurationException>(() => Services().AddJobQueue("jobs", q => q.Job<Email>("email")).AddJobQueue("jobs", q => q.Job<Email>("email")), "The same declaration twice declares the type twice.");
    }

    private static IServiceCollection Services() => new ServiceCollection().AddSentinelStorage();
}
