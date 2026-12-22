using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Internal;

/// <summary>A registered <see cref="IExpiryHandler{T}"/>; runs it without reflection (E-9).</summary>
internal abstract class ExpiryHandler(Type handlerType)
{
    public Type HandlerType { get; } = handlerType;

    public abstract Type RecordType { get; }

    public abstract Task RunAsync(IServiceProvider services, object record, CancellationToken cancellationToken);
}

internal sealed class ExpiryHandler<T>(Type handlerType) : ExpiryHandler(handlerType) where T : class
{
    public override Type RecordType => typeof(T);

    public override Task RunAsync(IServiceProvider services, object record, CancellationToken cancellationToken) =>
        services.GetRequiredService<IExpiryHandler<T>>().BeforePurgeAsync((T)record, cancellationToken);
}

/// <summary>Runs expiry handlers, each in a service scope of its own.</summary>
internal sealed class ExpiryHandlers(IServiceProvider services)
{
    private readonly AsyncLocal<Run?> current = new();

    public async Task RunAsync(ExpiryHandler handler, RecordId id, object record, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var place = $"{id.Model.Table}({id.PartitionKey}, {id.RowKey})";

        // A handler that writes to its own record finds it in the way, and would be called for it again without end.
        for (var outer = current.Value; outer is not null; outer = outer.Outer)
        {
            if (!outer.IsOver && outer.Id == id)
                throw new InvalidOperationException($"{handler.HandlerType.Name} writes to {place}, the expired record it is called for. The library deletes it afterwards.");
        }

        var run = new Run(id, current.Value);
        current.Value = run;
        try
        {
            await using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
            await handler.RunAsync(scope.ServiceProvider, record, cancellationToken);
        }
        catch (Exception exception) when (exception is StorageConflictException or UnitOfWorkTooLargeException)
        {
            // Of the handler's own writes: the caller of a write would take it for the outcome of that write.
            throw new InvalidOperationException($"{handler.HandlerType.Name} failed for the expired record {place}: {exception.Message}", exception);
        }
        finally
        {
            run.IsOver = true;
        }
    }

    private sealed class Run(RecordId id, Run? outer)
    {
        public RecordId Id => id;

        public Run? Outer => outer;

        /// <summary>Work the handler left running keeps the context but is no part of the call any more.</summary>
        public volatile bool IsOver;
    }
}
