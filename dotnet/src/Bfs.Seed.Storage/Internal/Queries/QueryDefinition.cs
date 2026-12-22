using System.Linq.Expressions;

namespace Bfs.Seed.Storage.Internal;

/// <summary>A query as declared, before its variables are evaluated. Immutable (Q-14).</summary>
/// <param name="Model">The store.</param>
/// <param name="PartitionKey">Null: all partitions.</param>
internal sealed record QueryDefinition(StoreModel Model, string? PartitionKey)
{
    public IReadOnlyList<LambdaExpression> Predicates { get; init; } = [];

    public bool IsOrdered { get; init; }

    /// <summary>The index to order by; null for key order.</summary>
    public IndexModel? OrderIndex { get; init; }

    public bool AllowsScan { get; init; }

    public bool AllowsClientEvaluation { get; init; }

    /// <summary>Q-29: the most records one call examines; null: no limit.</summary>
    public int? MaxScanned { get; init; }

    /// <summary>Q-26: the part of each record to return; null: the record.</summary>
    public Projection? Projection { get; init; }

    public bool IsNewestFirst => OrderIndex is not null && OrderIndex == Model.Newest;
}
