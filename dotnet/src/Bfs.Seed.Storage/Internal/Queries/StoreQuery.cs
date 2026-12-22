using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Bfs.Seed.Storage.Internal;

internal sealed class StoreQuery<T>(StorageCore core, QueryDefinition definition) : IStoreQuery<T>, INumberedPaging<T> where T : class
{
    public IStoreQuery<T> Where(Expression<Func<T, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return With(definition with { Predicates = [.. definition.Predicates, predicate] });
    }

    public IStoreQuery<T> OrderBy<TProperty>(Expression<Func<T, TProperty>> property) => OrderBy(property, descending: false);

    public IStoreQuery<T> OrderByDescending<TProperty>(Expression<Func<T, TProperty>> property) => OrderBy(property, descending: true);

    public IStoreQuery<T> NewestFirst()
    {
        var model = definition.Model;
        if (model.Newest is null)
            throw new InvalidOperationException($"{typeof(T).Name} does not use TrackAdded().");
        if (definition.PartitionKey is null && model.NewestAcrossPartitions is null)
            throw new InvalidOperationException($"{typeof(T).Name} does not use TrackAdded(acrossPartitions: true).");
        CheckUnordered();
        return With(definition with { IsOrdered = true, OrderIndex = model.Newest });
    }

    public IStoreQuery<T> AllowScan() => With(definition with { AllowsScan = true });

    public IStoreQuery<T> AllowClientEvaluation() => With(definition with { AllowsClientEvaluation = true });

    public QueryPlan Explain()
    {
        var plan = QueryPlanner.Plan(definition);
        return new QueryPlan(plan.Path, plan.Index?.Name, plan.FindForbidden() is not null);
    }

    public IStoreQuery<T> MaxScanned(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        return With(definition with { MaxScanned = count });
    }

    public IProjectedQuery<TResult> Select<TResult>(Expression<Func<T, TResult>> selector) where TResult : class
    {
        ArgumentNullException.ThrowIfNull(selector);
        return new ProjectedQuery<TResult>(core, definition with { Projection = Projection.Of(definition.Model, selector) });
    }

    public IAsyncEnumerable<Stored<T>> AsAsyncEnumerable(CancellationToken cancellationToken = default) => Runner.AsAsyncEnumerable(cancellationToken);

    public Task<IReadOnlyList<Stored<T>>> ToListAsync(CancellationToken cancellationToken = default) => Runner.ToListAsync(cancellationToken);

    public Task<Stored<T>?> FirstOrDefaultAsync(CancellationToken cancellationToken = default) => Runner.FirstOrDefaultAsync(cancellationToken);

    public Task<int> CountAsync(CancellationToken cancellationToken = default) => Runner.CountAsync(cancellationToken);

    public async Task<DeleteAllResult> DeleteAllAsync(DeleteAllOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await new BulkDelete(core, Runner.Plan(readsEverything: true)).RunAsync(options, cancellationToken);
    }

    public Task<Page<T>> PageAsync(int size, string? cursor = null, CancellationToken cancellationToken = default) => Runner.PageAsync(size, cursor, cancellationToken);

    public Task<NumberedPage<T>> PageAtAsync(int pageNumber, int pageSize, bool withTotal, CancellationToken cancellationToken) =>
        Runner.PageAtAsync(pageNumber, pageSize, withTotal, cancellationToken);

    private QueryRunner<T> Runner => new(core, definition, ToStored);

    private StoreQuery<T> With(QueryDefinition changed) => new(core, changed);

    private StoreQuery<T> OrderBy(LambdaExpression property, bool descending)
    {
        ArgumentNullException.ThrowIfNull(property);
        CheckUnordered();
        var model = definition.Model;
        var isGlobal = definition.PartitionKey is null;

        // One property, or the leading ones of an index over several as "x => new { x.A, x.B }" (Q-18); a text an index
        // normalizes is named through its function, as "x => Fold(x.A)" or "x => new { x.A, B = Fold(x.B) }" (Q-34).
        var members = OrderParts(property, model);
        if (!isGlobal && members is [(var member, null)] && !descending && model.KeyLayout.Parts is [var key] && key == member && model.KeyLayout.OrdersLikeItsPart)
            return With(definition with { IsOrdered = true });

        var kind = isGlobal ? IndexKind.OrderedInTable : IndexKind.Ordered;
        var candidates = members is null ? [] : model.Indexes
            .Where(i => i.Kind == kind && !i.IsEach && i.Descending == descending && i.Parts.Count >= members.Count
                && members.Select((m, n) => i.Parts[n] == m.Property && (m.IsSame is null ? !i.IsNormalized(m.Property) : i.IsNormalized(m.Property) && m.IsSame(i.Normalizer!))).All(fits => fits))
            .ToList();
        var index = candidates.FirstOrDefault(i => i.Parts.Count == members!.Count) ?? candidates.FirstOrDefault();
        if (index is null && isGlobal && model.GlobalIndexes.All(i => i.IsEach))
            throw new NotSupportedException("Only a query within one partition can be ordered.");
        return index is null
            ? throw new NotSupportedException($"Ordering {(descending ? "descending" : "ascending")} by '{property.Body}' needs an index in that direction{(isGlobal ? " with IndexScope.Global" : "")}.")
            : With(definition with { IsOrdered = true, OrderIndex = index });
    }

    /// <summary>The properties an ordering names, each as it is or through the function that normalizes it; null for any other expression.</summary>
    private static List<(PropertyModel Property, Func<Delegate, bool>? IsSame)>? OrderParts(LambdaExpression expression, StoreModel model)
    {
        var parameter = expression.Parameters[0];
        var body = Unconverted(expression.Body);
        IReadOnlyList<Expression> items = body is NewExpression { Arguments.Count: > 0 } created && created.Type.Name.Contains("AnonymousType", StringComparison.Ordinal)
            ? created.Arguments
            : [body];
        var result = new List<(PropertyModel, Func<Delegate, bool>?)>();
        foreach (var item in items)
        {
            if (Plain(item) is { } property)
                result.Add((property, null));
            else if (NormalizedAccess.Of(Unconverted(item), Plain) is var (normalized, isSame))
                result.Add((normalized, isSame));
            else
                return null;
        }

        return result;

        PropertyModel? Plain(Expression item) =>
            Unconverted(item) is MemberExpression { Member: System.Reflection.PropertyInfo info } access && access.Expression == parameter ? model.FindProperty(info) : null;

        static Expression Unconverted(Expression item)
        {
            while (item is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion)
                item = conversion.Operand;
            return item;
        }
    }

    private void CheckUnordered()
    {
        if (definition.IsOrdered)
            throw new NotSupportedException("The query is ordered already.");
    }

    private Stored<T> ToStored(Match match) =>
        new((T)match.Value!, match.Record.Row.ETag) { AddedAt = definition.Model.Newest is null ? null : match.Record.AddedAt };
}

/// <summary>A query made by <see cref="IStoreQuery{T}.Select"/> (Q-26): the query it was made from, returning the result of the selector.</summary>
internal sealed class ProjectedQuery<TResult>(StorageCore core, QueryDefinition definition) : IProjectedQuery<TResult>, INumberedPaging<TResult>
    where TResult : class
{
    public IAsyncEnumerable<Stored<TResult>> AsAsyncEnumerable(CancellationToken cancellationToken = default) => Runner.AsAsyncEnumerable(cancellationToken);

    public Task<IReadOnlyList<Stored<TResult>>> ToListAsync(CancellationToken cancellationToken = default) => Runner.ToListAsync(cancellationToken);

    public Task<Stored<TResult>?> FirstOrDefaultAsync(CancellationToken cancellationToken = default) => Runner.FirstOrDefaultAsync(cancellationToken);

    public Task<Page<TResult>> PageAsync(int size, string? cursor = null, CancellationToken cancellationToken = default) => Runner.PageAsync(size, cursor, cancellationToken);

    public Task<NumberedPage<TResult>> PageAtAsync(int pageNumber, int pageSize, bool withTotal, CancellationToken cancellationToken) =>
        Runner.PageAtAsync(pageNumber, pageSize, withTotal, cancellationToken);

    private QueryRunner<TResult> Runner => new(core, definition, ToStored);

    private Stored<TResult> ToStored(Match match) =>
        new((TResult)definition.Projection!.Apply(new RowValues(definition.Model, core.Mapper, match.Record.Values))!, match.Record.Row.ETag) { AddedAt = definition.Model.Newest is null ? null : match.Record.AddedAt };
}

/// <summary>
/// Runs a query for <see cref="StoreQuery{T}"/> and <see cref="ProjectedQuery{TResult}"/>, which differ in what they make of a
/// match. Every read of one partition is one that large units of work cannot be seen half applied in (U-15), whatever it
/// selects (Q-26) and wherever its budget ends (Q-29).
/// </summary>
internal sealed class QueryRunner<TItem>(StorageCore core, QueryDefinition definition, Func<Match, Stored<TItem>> convert) where TItem : class
{
    public async IAsyncEnumerable<Stored<TItem>> AsAsyncEnumerable([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var executor = new QueryExecutor(core, Plan(readsEverything: true));

        // U-15: a stream cannot be repeated, so it only completes what is committed before it starts.
        if (definition.PartitionKey is { } partitionKey)
            await core.Units.SettleAsync(definition.Model.Table, partitionKey, cancellationToken);
        await foreach (var match in executor.RunAsync(null, 100, cancellationToken))
            yield return convert(match);
        executor.ThrowIfBudgetEnded();
    }

    public async Task<IReadOnlyList<Stored<TItem>>> ToListAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await GuardedAsync<IReadOnlyList<Stored<TItem>>>(
            Plan(readsEverything: true),
            async executor =>
            {
                var result = new List<Stored<TItem>>();
                await foreach (var match in executor.RunAsync(null, ReadAhead.Everything, cancellationToken))
                    result.Add(convert(match));
                executor.ThrowIfBudgetEnded();
                return result;
            },
            cancellationToken);
    }

    public async Task<Stored<TItem>?> FirstOrDefaultAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await GuardedAsync(
            Plan(readsEverything: false),
            async executor =>
            {
                await foreach (var match in executor.RunAsync(null, 1, cancellationToken))
                    return convert(match);
                executor.ThrowIfBudgetEnded();
                return null;
            },
            cancellationToken);
    }

    /// <summary>Of the query itself; a query with Select has no count (Q-28).</summary>
    public async Task<int> CountAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await GuardedAsync(Plan(readsEverything: true), executor => executor.CountAsync(cancellationToken), cancellationToken);
    }

    public async Task<Page<TItem>> PageAsync(int size, string? cursor, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, 1000);
        cancellationToken.ThrowIfCancellationRequested();

        var plan = Plan(readsEverything: false);
        var after = cursor is null ? null : Cursor.Decode(plan, cursor, new QueryExecutor(core, plan).PositionLength);

        return await GuardedAsync(
            plan,
            async executor =>
            {
                // One more than the page holds shows whether there is a next one.
                var matches = new List<Match>(size + 1);
                await foreach (var match in executor.RunAsync(after, size + 1, cancellationToken))
                {
                    matches.Add(match);
                    if (matches.Count > size)
                        break;
                }

                if (matches.Count > size)
                    return new Page<TItem>([.. matches.Take(size).Select(convert)], Cursor.Encode(plan, matches[size - 1].Position));

                // Q-30: the budget ended first. Everything up to the last record examined has been decided, so the next page starts behind it.
                if (executor.BudgetEnded && (executor.StoppedAt ?? after) is { } stopped)
                    return new Page<TItem>([.. matches.Select(convert)], Cursor.Encode(plan, stopped)) { ScanBudgetEnded = true };
                return new Page<TItem>([.. matches.Select(convert)], null);
            },
            cancellationToken);
    }

    public async Task<NumberedPage<TItem>> PageAtAsync(int pageNumber, int pageSize, bool withTotal, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (items, total) = await GuardedAsync(
            Plan(readsEverything: withTotal),
            executor => executor.PageAtAsync((pageNumber - 1) * pageSize, pageSize, withTotal, cancellationToken),
            cancellationToken);
        return new NumberedPage<TItem>([.. items.Select(convert)], pageNumber, pageSize, total);
    }

    /// <summary>
    /// U-15: a read of one partition never shows a large unit of work half applied; it runs again if one was committed
    /// meanwhile. Queries over all partitions are not guarded. Every run has an executor of its own and with it the whole
    /// budget (Q-29), and what the budget makes of the read - a page that ends early (Q-30) or the exception of Q-31 - is
    /// part of what is checked: a budget that only the rows of a unit half applied used up does not end the call.
    /// </summary>
    private async Task<TResult> GuardedAsync<TResult>(QueryPlanner plan, Func<QueryExecutor, Task<TResult>> read, CancellationToken cancellationToken)
    {
        if (definition.PartitionKey is not { } partitionKey || !core.Units.Guards(definition.Model.Table, partitionKey))
            return await read(new QueryExecutor(core, plan));

        var (result, exceeded) = await core.Units.ReadAsync(
            definition.Model.Table,
            partitionKey,
            async () =>
            {
                try
                {
                    return (await read(new QueryExecutor(core, plan)), (ExceptionDispatchInfo?)null);
                }
                catch (ScanBudgetExceededException exception)
                {
                    return (default(TResult)!, ExceptionDispatchInfo.Capture(exception));
                }
            },
            cancellationToken);
        exceeded?.Throw();
        return result;
    }

    /// <summary>The plan, or the exception for a permission the query lacks (Q-3, Q-6).</summary>
    public QueryPlanner Plan(bool readsEverything)
    {
        var plan = QueryPlanner.Plan(definition);
        if (!definition.AllowsClientEvaluation && plan.FindForbidden() is { } condition)
            throw new NotSupportedException($"The condition '{condition.Expression}' cannot be evaluated by Table Storage. Call AllowClientEvaluation() to filter after reading.");

        // The newest records without conditions are found without reading the rest (N-8).
        var isBounded = definition.IsNewestFirst && !readsEverything && definition.Predicates.Count == 0;

        // Q-20: an index of scope Global reads only its range, or as far as a page needs.
        isBounded |= plan is { Path: AccessPath.Index, Index.Kind: IndexKind.OrderedInTable }
            && (plan.IsRestrictedGlobally || !readsEverything && definition.Predicates.Count == 0);
        // Q-22: equality on the first partition part reads known partitions only, as In(partition) does.
        if (definition.PartitionKey is null && !definition.AllowsScan && !isBounded && !plan.IsPartitionEquality)
            throw new ScanNotAllowedException(definition.Model.Table);
        return plan;
    }
}

/// <summary>What <c>PageAtAsync</c> of <see cref="NumberedPaging"/> uses when the query is one of the library.</summary>
internal interface INumberedPaging<T> where T : class
{
    Task<NumberedPage<T>> PageAtAsync(int pageNumber, int pageSize, bool withTotal, CancellationToken cancellationToken);
}
