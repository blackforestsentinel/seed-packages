using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Internal;

/// <summary>The job queues, job types and handlers of a service collection (J-2).</summary>
internal sealed class JobRegistry
{
    public const int MaxKindLength = 100;

    private readonly Dictionary<Type, JobType> byType = [];
    private readonly Dictionary<(string Queue, string Kind), JobType> byKind = [];
    private readonly List<(Type Job, Type Handler)> handlers = [];
    private readonly HashSet<string> queues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JobWireFormat> formats = new(StringComparer.Ordinal);
    private readonly List<(JobType Type, LegacyJob Legacy)> legacyJobs = [];

    public static JobRegistry Of(IServiceCollection services)
    {
        if (services.FirstOrDefault(s => s.ServiceType == typeof(JobRegistry))?.ImplementationInstance is JobRegistry existing)
            return existing;
        var created = new JobRegistry();
        services.AddSingleton(created);
        return created;
    }

    /// <summary>Checks everything before it declares anything, so that a mistake leaves the registry as it was.</summary>
    public void AddQueue(string queueName, IReadOnlyList<(Type Type, string Kind)> jobs, IReadOnlyList<LegacyJob>? legacy = null, IReadOnlyList<JobWireFormat>? sendAs = null)
    {
        if (!IsQueueName(queueName))
        {
            throw new StoreConfigurationException(
                $"'{queueName}' is not a queue name: 3 to 63 lower-case letters, digits and single hyphens, starting and ending with a letter or digit.");
        }

        var kinds = new HashSet<string>(byKind.Keys.Where(k => k.Queue == queueName).Select(k => k.Kind), StringComparer.Ordinal);
        var types = new HashSet<Type>();
        foreach (var (type, kind) in jobs)
        {
            if (!IsKind(kind))
                throw new StoreConfigurationException($"'{kind}' is not a job kind: 1 to {MaxKindLength} characters of letters, digits and - _ .");
            if (!kinds.Add(kind))
                throw new StoreConfigurationException($"The kind {kind} is declared twice in queue {queueName}.");
            if (byType.TryGetValue(type, out var declared))
                throw new StoreConfigurationException($"{type.Name} is declared already, as {declared.Kind} in queue {declared.Queue}.");
            if (!types.Add(type))
                throw new StoreConfigurationException($"{type.Name} is declared twice in queue {queueName}.");
        }

        // J-12: legacy messages only for types of this declaration, one parser each.
        var legacyTypes = new HashSet<Type>();
        foreach (var accepted in legacy ?? [])
        {
            if (!types.Contains(accepted.Type))
                throw new StoreConfigurationException($"AcceptLegacy<{accepted.Type.Name}> needs Job<{accepted.Type.Name}> in the same declaration of queue {queueName}.");
            if (!legacyTypes.Add(accepted.Type))
                throw new StoreConfigurationException($"AcceptLegacy<{accepted.Type.Name}> is called twice for queue {queueName}.");
        }

        // J-16: all declarations of a queue that name a format name the same one.
        JobWireFormat? format = formats.TryGetValue(queueName, out var known) ? known : null;
        foreach (var given in sendAs ?? [])
        {
            if (!Enum.IsDefined(given))
                throw new StoreConfigurationException($"SendAs({given}) for queue {queueName}: there is no such JobWireFormat.");
            if (format is { } other && other != given)
                throw new StoreConfigurationException($"Queue {queueName} is declared with SendAs({other}) and with SendAs({given}).");
            format = given;
        }

        if (format is { } agreed)
            formats[queueName] = agreed;
        queues.Add(queueName);
        foreach (var (type, kind) in jobs)
        {
            var jobType = (JobType)Activator.CreateInstance(typeof(JobType<>).MakeGenericType(type), queueName, kind)!;
            byType.Add(type, jobType);
            byKind.Add((queueName, kind), jobType);
        }

        foreach (var accepted in legacy ?? [])
            legacyJobs.Add((byType[accepted.Type], accepted));
    }

    /// <summary>Every declared job type.</summary>
    public IReadOnlyCollection<JobType> Declared => byType.Values;

    /// <summary>Whether a queue is declared with AddJobQueue, with or without jobs.</summary>
    public bool IsDeclared(string queue) => queues.Contains(queue);

    /// <summary>J-16: the format in which jobs are sent to a queue; null for a queue that is not declared.</summary>
    public JobWireFormat? FormatOf(string queue) =>
        !IsDeclared(queue) ? null : formats.GetValueOrDefault(queue, JobWireFormat.Envelope);

    /// <summary>J-12: the parsers of messages without envelope, in the order of declaration.</summary>
    public IReadOnlyList<(JobType Type, LegacyJob Legacy)> LegacyJobs => legacyJobs;

    public void AddHandler(Type job, Type handler) => handlers.Add((job, handler));

    public JobType? Find(Type type) => byType.GetValueOrDefault(type);

    public JobType? Find(string queue, string kind) => byKind.GetValueOrDefault((queue, kind));

    public bool HasHandler(JobType type) => handlers.Any(h => h.Job == type.Type);

    /// <summary>J-2: handlers only for declared types, one each.</summary>
    public void ValidateHandlers()
    {
        foreach (var group in handlers.GroupBy(h => h.Job))
        {
            if (!byType.ContainsKey(group.Key))
                throw new StoreConfigurationException($"{group.First().Handler.Name} handles {group.Key.Name}, which is not declared with AddJobQueue.");
            if (group.Count() > 1)
                throw new StoreConfigurationException($"{group.Key.Name} has more than one handler: {string.Join(", ", group.Select(h => h.Handler.Name))}.");
        }
    }

    public static bool IsQueueName(string? name) =>
        name is { Length: >= 3 and <= 63 }
        && name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')
        && name[0] != '-' && name[^1] != '-' && !name.Contains("--", StringComparison.Ordinal);

    public static bool IsKind(string? kind) =>
        kind is { Length: >= 1 and <= MaxKindLength } && kind.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}

/// <summary>A declared job type; runs its handler without reflection on every call.</summary>
internal abstract class JobType(string queue, string kind)
{
    public string Queue { get; } = queue;

    public string Kind { get; } = kind;

    public abstract Type Type { get; }

    public abstract object? ResolveHandler(IServiceProvider services);

    public abstract Task HandleAsync(object handler, object job, JobContext context, CancellationToken cancellationToken);

    public abstract Task GiveUpAsync(object handler, object job, JobContext context, Exception exception, CancellationToken cancellationToken);
}

internal sealed class JobType<TJob>(string queue, string kind) : JobType(queue, kind) where TJob : class
{
    public override Type Type => typeof(TJob);

    public override object? ResolveHandler(IServiceProvider services) => services.GetService<IJobHandler<TJob>>();

    public override Task HandleAsync(object handler, object job, JobContext context, CancellationToken cancellationToken) =>
        ((IJobHandler<TJob>)handler).HandleAsync((TJob)job, context, cancellationToken);

    public override Task GiveUpAsync(object handler, object job, JobContext context, Exception exception, CancellationToken cancellationToken) =>
        ((IJobHandler<TJob>)handler).GiveUpAsync((TJob)job, context, exception, cancellationToken);
}
