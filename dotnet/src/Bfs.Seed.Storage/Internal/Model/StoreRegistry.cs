using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Internal;

/// <summary>All stores of a service collection.</summary>
internal sealed class StoreRegistry
{
    private readonly Dictionary<Type, StoreModel> byType = [];

    public static StoreRegistry Of(IServiceCollection services)
    {
        if (services.FirstOrDefault(s => s.ServiceType == typeof(StoreRegistry))?.ImplementationInstance is StoreRegistry existing)
            return existing;
        var created = new StoreRegistry();
        services.AddSingleton(created);
        return created;
    }

    public void Add(StoreModel model)
    {
        if (byType.ContainsKey(model.Type))
            throw new StoreConfigurationException($"{model.Type.Name} is registered twice.");
        foreach (var twin in byType.Values.Where(other => IsSameTable(other.Table, model.Table)))
        {
            // Rows of two stores are told apart by their kind or, for confined stores, by their partitions (K-10, K-11).
            var sharesPartitions = twin.Scope.Overlaps(model.Scope);
            if (twin.Kind == model.Kind && sharesPartitions && twin.Scope.IsAll && model.Scope.IsAll)
            {
                throw new StoreConfigurationException(model.Kind is null
                    ? $"{model.Type.Name} and {twin.Type.Name} share table {model.Table} without a kind; only one type per table can go without."
                    : $"{model.Type.Name} and {twin.Type.Name} have the same kind {model.Kind} in table {model.Table}.");
            }

            if (sharesPartitions && (twin.Kind == model.Kind || twin.RawKeys || model.RawKeys))
            {
                throw new StoreConfigurationException(
                    $"{model.Type.Name} ({model.Scope}) and {twin.Type.Name} ({twin.Scope}) share partitions of table {model.Table}"
                    + (twin.Kind == model.Kind ? " with the same kind" : ", and a store with RawKeys cannot share partitions with any other")
                    + "; confine them to different partitions with ConfineToPartitions().");
            }

            if (twin.Kind != model.Kind)
                continue;
            if (twin.NewestAcrossPartitions is not null && model.NewestAcrossPartitions is not null)
                throw new StoreConfigurationException($"{model.Type.Name} and {twin.Type.Name} share table {model.Table} with the same kind; only one of them can use TrackAdded(acrossPartitions: true).");
            if (model.Indexes.FirstOrDefault(i => i.Kind == IndexKind.UniqueInTable && twin.Indexes.Any(o => o.Kind == IndexKind.UniqueInTable && o.Name == i.Name)) is { } index)
                throw new StoreConfigurationException($"{model.Type.Name} and {twin.Type.Name} share table {model.Table} with the same kind and both have a global unique index named {index.Name}; give one of them another name.");
        }

        byType.Add(model.Type, model);
    }

    public IReadOnlyCollection<StoreModel> All => byType.Values;

    /// <summary>The store that owns a record: of the kind, and of the partition if several confined stores have that kind.</summary>
    public StoreModel? Find(string table, string? kind, string partitionKey) =>
        byType.Values.FirstOrDefault(m => IsSameTable(m.Table, table) && m.Kind == kind && m.Scope.Contains(partitionKey));

    public StoreModel? Find(Type type) => byType.GetValueOrDefault(type);

    /// <summary>U-8: one type of the table declares it for all.</summary>
    public bool UsesLargeUnits(string table) => byType.Values.Any(m => m.UsesLargeUnits && IsSameTable(m.Table, table));

    /// <summary>True if a store of this app has the partition: all of them unless they are confined (K-10).</summary>
    public bool HasPartition(string table, string partitionKey) =>
        byType.Values.Any(m => IsSameTable(m.Table, table) && (m.Scope.IsAll || m.Scope.Contains(partitionKey)));

    /// <summary>The tables with large units of work, each once.</summary>
    public IReadOnlyList<string> TablesWithLargeUnits() =>
        [.. byType.Values.Where(m => m.UsesLargeUnits).Select(m => m.Table).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Table names are case-insensitive.</summary>
    public static bool IsSameTable(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
