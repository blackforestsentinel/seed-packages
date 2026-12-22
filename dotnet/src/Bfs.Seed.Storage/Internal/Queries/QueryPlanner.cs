using System.Security.Cryptography;
using System.Text;

namespace Bfs.Seed.Storage.Internal;

/// <summary>A query with its conditions and the way to its records (Q-7).</summary>
internal sealed class QueryPlanner
{
    private QueryPlanner(QueryDefinition definition, IReadOnlyList<Condition> conditions)
    {
        Definition = definition;
        Conditions = conditions;
    }

    public QueryDefinition Definition { get; }

    public StoreModel Model => Definition.Model;

    /// <summary>All have to match. They are evaluated on every record read.</summary>
    public IReadOnlyList<Condition> Conditions { get; }

    public AccessPath Path { get; private set; }

    /// <summary>The index for <see cref="AccessPath.Index"/>.</summary>
    public IndexModel? Index { get; private set; }

    /// <summary>The row keys to read: of records, or of index rows for <see cref="AccessPath.Index"/>. Empty: nothing matches.</summary>
    public IReadOnlyList<KeyInterval> Intervals { get; private set; } = [];

    /// <summary>For <see cref="AccessPath.PartitionRange"/>: the PartitionKeys to read, sorted (Q-21).</summary>
    public IReadOnlyList<KeyInterval>? PartitionIntervals { get; private set; }

    /// <summary>The first partition part is restricted to single values: no scan of unknown partitions (Q-22).</summary>
    public bool IsPartitionEquality { get; private set; }

    /// <summary>The index whose order the results have: that of OrderBy, or the index of scope Global a query over all partitions reads (Q-20).</summary>
    public IndexModel? OrderIndex => Definition.OrderIndex ?? (Index is { Kind: IndexKind.OrderedInTable } ? Index : null);

    /// <summary>A condition restricts the rows read from an index of scope Global, so the query does not read the table (Q-20).</summary>
    public bool IsRestrictedGlobally { get; private set; }

    /// <summary>
    /// Every row of the intervals whose value was not cut belongs to a match, so matches can be counted and skipped without
    /// reading their records (Q-17): an index within the partition, and no condition beyond those the intervals express.
    /// </summary>
    public bool IndexRowsAreMatches { get; private set; }

    /// <summary>For a query with Select: what it reads of each record (Q-27); null: all of it.</summary>
    public RowSelection? Selection { get; private set; }

    /// <summary>
    /// A query with Select whose conditions only read stored properties: selector and conditions get the values of each row and no
    /// record is constructed (Q-26, Q-27). False with a condition that needs the record, which is then constructed from the whole row.
    /// </summary>
    public bool DecidesOnValues { get; private set; }

    public static QueryPlanner Plan(QueryDefinition definition)
    {
        var plan = new QueryPlanner(definition, ConditionTranslator.Translate(definition.Model, definition.Predicates));
        plan.ChoosePath();
        if (plan.Conditions is [ConstantCondition { Value: false }])
            plan.Intervals = [];
        plan.Selection = plan.ChooseSelection();
        return plan;
    }

    public CompiledCondition? FindForbidden() => Find(Conditions);

    /// <summary>Conditions on the key that the intervals express already.</summary>
    public IEnumerable<Condition> CoveredByKeyRange()
    {
        if (Path != AccessPath.KeyRange)
            yield break;
        foreach (var part in Model.KeyLayout.Parts)
        {
            var conditions = Conditions.OfType<PropertyCondition>().Where(c => c.Property == part && c is not OneOfCondition && c.Ranges is not null).ToList();
            foreach (var condition in conditions)
                yield return condition;
            if (!conditions.Any(c => c.IsEquality))
                yield break;
        }
    }

    /// <summary>Identifies the query for cursors: equal in every process for equal conditions, order and partition.</summary>
    public byte[] Fingerprint()
    {
        var text = new StringBuilder();
        text.Append(Model.Table.ToLowerInvariant()).Append('\n').Append(Model.Kind).Append('\n')
            .Append(Definition.PartitionKey is null ? "*" : "=" + Definition.PartitionKey).Append('\n')
            .Append(OrderIndex is { } index ? $"{index.Name} {index.PartNames} {index.Descending}{(index.KeysDescending ? " keys descending" : "")}" : "key").Append('\n');
        foreach (var condition in Conditions)
        {
            condition.Describe(text);
            text.Append('\n');
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))[..12];
    }

    private static CompiledCondition? Find(IEnumerable<Condition> conditions) => conditions
        .Select(c => c switch
        {
            CompiledCondition { NeedsClientEvaluation: true } compiled => compiled,
            CombinedCondition combined => Find(combined.Operands),
            _ => null,
        })
        .FirstOrDefault(c => c is not null);

    private void ChoosePath()
    {
        var conditions = Conditions.OfType<PropertyCondition>().ToList();
        if (Definition.PartitionKey is null)
        {
            // Q-22: equality on the first partition part reads those partitions only, unless OrderBy asks for the order of an index.
            if (!Definition.IsNewestFirst && Definition.OrderIndex is null && PartitionRanges.Of(Model, Conditions) is { } partitions)
            {
                Use(AccessPath.PartitionRange, null, [Model.KeyLayout.Whole]);
                (PartitionIntervals, IsPartitionEquality) = partitions;
                return;
            }

            var global = Definition.IsNewestFirst ? null
                : Definition.OrderIndex ?? Model.Indexes.FirstOrDefault(i => i.Kind == IndexKind.OrderedInTable && ConditionsFor(i, conditions).Any(c => IsUsable(i, c)));
            if (global is not null)
            {
                var usable = ConditionsFor(global, conditions);
                Use(AccessPath.Index, global, RangeOf(global, usable, null));
                IsRestrictedGlobally = usable.Any(c => IsUsable(global, c));
                return;
            }

            Use(Definition.IsNewestFirst ? AccessPath.Index : AccessPath.TableScan, Definition.OrderIndex,
                [Definition.IsNewestFirst ? Model.NewestAcrossPartitions!.Whole : Model.KeyLayout.Whole]);
            return;
        }

        var range = Model.KeyLayout.Restrict(conditions);
        if (Model.KeyLayout.Parts.All(part => conditions.Any(c => c.Property == part && c.IsEquality)))
            Use(AccessPath.PointRead, null, range!);
        else if (Definition.OrderIndex is { } order)
            UseOrdered(order, ConditionsFor(order, conditions));
        else if (range is not null)
            Use(AccessPath.KeyRange, null, range);
        else if (FindIndex(conditions) is not { } index)
            Use(AccessPath.PartitionScan, null, [Model.KeyLayout.Whole]);
        else if (index.IsUnique)
            Use(AccessPath.Index, index, RowsOf(index, conditions));
        else
            UseOrdered(index, ConditionsFor(index, conditions));
    }

    /// <summary>
    /// Q-27: the properties of the selector, those the conditions read, and those that tell whether an index row still belongs to
    /// its record (Q-12, I-25).
    /// </summary>
    private RowSelection? ChooseSelection()
    {
        if (Definition.Projection is not { } projection)
            return null;
        var needed = new HashSet<PropertyModel>(projection.Properties);
        foreach (var predicate in Definition.Predicates)
        {
            // A condition that uses the record as a whole needs all of it, constructed as a full read constructs it.
            if (Projection.ReadsOf(Model, predicate) is not { } reads)
                return null;
            needed.UnionWith(reads);
        }

        if (Conditions.Any(c => c.NeedsRecord))
            return null;

        // Selector and conditions get the values of the row and no record.
        DecidesOnValues = true;

        // Except where only the type can say what a missing column stands for: that takes a record, and a record its constructor's columns.
        if (needed.Any(p => ReferenceEquals(Model.DefaultOf(p), StoreModel.Missing)))
            needed.UnionWith(Model.ConstructorProperties);
        needed.UnionWith(Index?.Parts ?? []);
        needed.UnionWith(OrderIndex?.Parts ?? []);
        return needed.Count == Model.Properties.Count ? null : RowSelection.Of(Model, needed);
    }

    private void UseOrdered(IndexModel index, List<PropertyCondition> conditions)
    {
        var covered = new HashSet<Condition>();
        Use(AccessPath.Index, index, RangeOf(index, conditions, covered));
        IndexRowsAreMatches = !index.IsNewest && Conditions.All(c => covered.Contains(c is NormalizedCondition normalized ? normalized.Inner : c));
    }

    /// <summary>
    /// The conditions an index can read its rows by. An index with a normalizer holds normalized texts (I-29): for its string
    /// properties only the conditions written with its function count, as conditions on the normalized values, and a condition
    /// on the property itself does not (Q-33). Any other index takes the conditions on the properties.
    /// </summary>
    private List<PropertyCondition> ConditionsFor(IndexModel index, List<PropertyCondition> conditions)
    {
        if (index.Normalizer is not { } normalizer || index.IsUnique)
            return conditions;
        return [.. conditions.Where(c => !index.IsNormalized(c.Property)),
            .. Conditions.OfType<NormalizedCondition>().Where(c => index.IsNormalized(c.Inner.Property) && normalizer.Equals(c.Normalizer)).Select(c => c.Inner)];
    }

    private void Use(AccessPath path, IndexModel? index, IReadOnlyList<KeyInterval> intervals) => (Path, Index, Intervals) = (path, index, intervals);

    private IndexModel? FindIndex(List<PropertyCondition> conditions) =>
        Model.Indexes.FirstOrDefault(i => i is { Kind: IndexKind.UniqueInPartition, HasNormalize: false }
            && (i.Parts.Count == 1 ? conditions.Any(c => IsUsable(i, c)) : i.Parts.All(part => conditions.Any(c => IsValueOf(part, c)))))
        ?? Model.Indexes.FirstOrDefault(i => i.Kind == IndexKind.Ordered && ConditionsFor(i, conditions).Any(c => IsUsable(i, c)));

    /// <summary>The condition restricts the first property of the index, so the index can find its records.</summary>
    private static bool IsUsable(IndexModel index, PropertyCondition condition)
    {
        if (condition.Property != index.Parts[0] || condition.Ranges is null || condition is ElementCondition != index.IsEach)
            return false;
        // A unique index has no rows for null and cannot be read in value order.
        return !index.IsUnique || !condition.MatchesNull && (condition.IsEquality || condition is OneOfCondition);
    }

    /// <summary>The condition fixes the property to one value other than null.</summary>
    private static bool IsValueOf(PropertyModel property, PropertyCondition condition) =>
        condition.Property == property && condition is { IsEquality: true, Ranges: [{ Low: not null }] };

    /// <summary>
    /// The rows of a non-unique index that the conditions leave: equality on any number of leading properties, then ranges on
    /// the next (I-19). <paramref name="covered"/> receives the conditions that the result expresses completely.
    /// </summary>
    private static IReadOnlyList<KeyInterval> RangeOf(IndexModel index, List<PropertyCondition> conditions, HashSet<Condition>? covered)
    {
        var layout = index.Layout;
        if (index.IsNewest)
            return [layout.Whole];
        var lead = "";
        for (var i = 0; ; i++)
        {
            var part = index.Parts[i];
            var usable = conditions.Where(c => c.Property == part && c.Ranges is not null && c is ElementCondition == index.IsEach).ToList();
            if (i < index.Parts.Count - 1 && usable.FirstOrDefault(c => c.IsEquality) is { } equality)
            {
                lead += layout.PartPosition(equality.Ranges is [{ Low: { } value }] ? value : null);
                covered?.Add(equality);
                continue;
            }

            IReadOnlyList<KeyInterval> result = [lead.Length == 0 ? layout.Whole : layout.Leading(lead)];
            foreach (var condition in usable)
            {
                result = KeyInterval.Intersect(result, layout.Restrict(condition.Ranges!, condition.MatchesNull, lead));
                if (layout.IsExact(condition.Ranges!, lead))
                    covered?.Add(condition);
            }

            return result;
        }
    }

    private static IReadOnlyList<KeyInterval> RowsOf(IndexModel index, List<PropertyCondition> conditions)
    {
        if (index.Parts.Count > 1)
        {
            var value = new CompositeValue([.. index.Parts.Select(part => conditions.First(c => IsValueOf(part, c)).Ranges![0].Low)]);
            return IndexModel.IsTooLong(value) ? [] : [KeyInterval.Point(index.UniqueRow(value))];
        }

        return [.. conditions.First(c => IsUsable(index, c)).Ranges!
            .Select(r => r.Low!)
            .Where(value => !IndexModel.IsTooLong(value))
            .Select(value => KeyInterval.Point(index.UniqueRow(value)))];
    }
}
