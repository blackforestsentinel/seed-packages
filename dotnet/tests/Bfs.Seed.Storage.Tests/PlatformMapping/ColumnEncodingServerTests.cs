using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC M-12, M-13: which conditions on encoded properties reach the server. Needs the log of the fake.</summary>
[Trait("Area", "Mapping")]
public sealed class ColumnEncodingServerTests() : FakeStorageTest
{
    private const int Count = 200;

    /// <summary>Conditions that neither null nor the default of the property fulfils and whose encoding keeps the comparison.</summary>
    private static readonly Dictionary<string, Expression<Func<Contract, bool>>> ServerConditions = new()
    {
        ["enum as int equality"] = x => x.Role == Role.Owner,
        ["enum as int range"] = x => x.Role > Role.Admin,
        ["enum as int Contains"] = x => new[] { Role.Owner, (Role)9 }.Contains(x.Role),
        ["decimal as double equality"] = x => x.Price == 2.5m,
        ["decimal as double range"] = x => x.Price >= 240m,
        ["codec with order: range"] = x => x.Budget > new Money(19_000),
        ["codec with order: equality"] = x => x.Budget == new Money(700),
        ["codec with equality: equality"] = x => x.Label == new Tag("l7"),
        ["codec with equality: Contains"] = x => new[] { new Tag("l7"), new Tag("l8") }.Contains(x.Label!),
        ["codec to a date: range"] = x => x.Since > new Era(2190),
    };

    /// <summary>Conditions the encoding does not keep: the library evaluates them on all rows of the partition.</summary>
    private static readonly Dictionary<string, Expression<Func<Contract, bool>>> LibraryConditions = new()
    {
        ["codec with equality: a range by string.Compare is not kept"] = x => string.CompareOrdinal(x.Email, "b") < 0,
        ["codec without comparisons: equality"] = x => x.Spot == new Point(7, 7),
        ["StartsWith on a string with a codec"] = x => x.Email != null && x.Email.StartsWith("e7"),
        ["decimal as double with a constant a double does not hold"] = x => x.Price == 2.50000000000000000001m,
    };

    public static TheoryData<string> ServerConditionNames => [.. ServerConditions.Keys];

    public static TheoryData<string> LibraryConditionNames => [.. LibraryConditions.Keys];

    [StorageTheory, MemberData(nameof(ServerConditionNames))]
    [Trait("Rule", "M-12")]
    [Trait("Rule", "M-13")]
    public async Task Conditions_kept_by_the_encoding_are_evaluated_by_the_server(string what)
    {
        var host = await HostWithContractsAsync();
        var condition = ServerConditions[what];

        var result = await host.Store<Contract>().In("t").Query().Where(condition).ToListAsync();

        Check.Sequence(Contracts().Where(condition.Compile()).Select(x => x.Id), result.Select(x => x.Value.Id), $"{what}: {condition}.");
        Assert.True(host.Fake.RowsReturned < Count / 2, $"{what}: the backend returned {host.Fake.RowsReturned} rows for {result.Count} match(es), so the condition was not sent. Calls:\n{host.Fake.Log}");
    }

    [StorageTheory, MemberData(nameof(LibraryConditionNames))]
    [Trait("Rule", "M-13")]
    public async Task Conditions_the_encoding_does_not_keep_are_evaluated_by_the_library(string what)
    {
        var host = await HostWithContractsAsync();
        var condition = LibraryConditions[what];

        var result = await host.Store<Contract>().In("t").Query().Where(condition).ToListAsync();

        Check.Sequence(Contracts().Where(condition.Compile()).Select(x => x.Id), result.Select(x => x.Value.Id), $"{what}: {condition}.");
        Check.Equal(Count, host.Fake.RowsReturned, $"{what}: all rows are read and checked by the library. Calls:\n{host.Fake.Log}");
        Check.Equal(false, host.Store<Contract>().In("t").Query().Where(condition).Explain().RequiresClientEvaluation, "Needs no AllowClientEvaluation (Q-3).");
    }

    [StorageFact]
    [Trait("Rule", "M-13")]
    public async Task The_server_filter_holds_the_encoded_constant()
    {
        var recorder = new FilterRecorder(Env.Connect().Backend);
        var store = Host(s => s.AddSingleton<IStorageBackend>(recorder).AddStore<Contract>(Table, Contract.Declare)).Store<Contract>();

        await store.In("t").Query().Where(x => x.Label == new Tag("l7") && x.Role == Role.Owner && x.Price > 1.5m && x.Budget > new Money(3)).ToListAsync();

        var compares = Leaves(Check.NotNull(recorder.Filters.Single(), "One query with a filter.")).Where(c => c.Column is not ("RowKey" or "PartitionKey")).ToDictionary(c => c.Column, c => c.Value);
        Check.Equal("T|l7", compares["Label"], "The tag as the codec writes it.");
        Check.Equal(4, compares["Role"], "Role.Owner as its number.");
        Check.Equal(1.5, compares["Price"], "The decimal as a double.");
        Check.Equal(3L, compares["Budget"], "Money as its cents.");
    }

    private static IEnumerable<TableFilter.Compare> Leaves(TableFilter filter) => filter switch
    {
        TableFilter.Compare compare => [compare],
        TableFilter.And and => and.Filters.SelectMany(Leaves),
        TableFilter.Or or => or.Filters.SelectMany(Leaves),
        _ => [],
    };

    /// <summary>Passes every call on and notes the filters of queries.</summary>
    private sealed class FilterRecorder(IStorageBackend inner) : IStorageBackend
    {
        public List<TableFilter?> Filters { get; } = [];

        public Task<TableRow?> GetRowAsync(string table, string partitionKey, string rowKey, CancellationToken cancellationToken = default) =>
            inner.GetRowAsync(table, partitionKey, rowKey, cancellationToken);

        public Task<RowPage> QueryRowsAsync(string table, TableFilter? filter, int maxRows, string? continuation, CancellationToken cancellationToken = default)
        {
            Filters.Add(filter);
            return inner.QueryRowsAsync(table, filter, maxRows, continuation, cancellationToken);
        }

        public Task<IReadOnlyList<Azure.ETag>> ExecuteAsync(string table, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken = default) =>
            inner.ExecuteAsync(table, operations, cancellationToken);

        public Task WriteBlobAsync(string container, string name, BinaryData content, CancellationToken cancellationToken = default) =>
            inner.WriteBlobAsync(container, name, content, cancellationToken);

        public Task<BinaryData?> ReadBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
            inner.ReadBlobAsync(container, name, cancellationToken);

        public Task<bool> DeleteBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
            inner.DeleteBlobAsync(container, name, cancellationToken);
    }

    private async Task<TestHost> HostWithContractsAsync()
    {
        var host = Host<Contract>(s => Contract.Declare(s.Column(x => x.Email, new ReversedCodec())));
        var store = host.Store<Contract>();
        foreach (var chunk in Contracts().Chunk(100))
        {
            var unit = store.In("t").BeginUnitOfWork();
            foreach (var contract in chunk)
                unit.Add(contract);
            await unit.CommitAsync();
        }

        host.Fake.ClearLog();
        return host;
    }

    private static IEnumerable<Contract> Contracts() => Enumerable.Range(0, Count).Select(i => new Contract("t", $"k{i:000}")
    {
        Role = i == 7 ? Role.Owner : Role.Editor,
        Price = i * 1.25m,
        Budget = new Money(i * 100),
        Label = new Tag($"l{i}"),
        Spot = new Point(i, i),
        Since = new Era(2000 + i),
        Email = $"e{i}",
    });
}
