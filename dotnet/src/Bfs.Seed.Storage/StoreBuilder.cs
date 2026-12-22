using System.Linq.Expressions;
using Bfs.Seed.Storage.Internal;

namespace Bfs.Seed.Storage;

/// <summary>Where a unique index holds, or what a non-unique one spans.</summary>
public enum IndexScope
{
    /// <summary>Unique per partition; enforced atomically with the write.</summary>
    Partition,

    /// <summary>Unique in the table, across partitions; enforced with claims (SPEC I-10 and following).</summary>
    Global,
}

/// <summary>Choices for a non-unique index, see <see cref="StoreBuilder{T}.Index(Expression{Func{T, object}}, IndexOptions)"/>.</summary>
public sealed record IndexOptions
{
    /// <summary>The name of the index; null: the property name, for several properties their names joined by <c>_</c>.</summary>
    public string? Name { get; init; }

    /// <summary>Orders the values descending; the index then serves OrderByDescending.</summary>
    public bool Descending { get; init; }

    /// <summary>Records with the same value come in descending instead of ascending key order (SPEC Q-18).</summary>
    public bool KeysDescending { get; init; }

    /// <summary>
    /// <see cref="IndexScope.Global"/>: the index spans all partitions and serves <see cref="IStore{T}.QueryAllPartitions"/>
    /// instead of queries within a partition, at the cost of writes outside the batch of the record (SPEC I-25 to I-28).
    /// </summary>
    public IndexScope Scope { get; init; } = IndexScope.Partition;

    /// <summary>
    /// Applied to the string values of the index before they are indexed, e.g. <c>Text.Fold</c> with
    /// <c>static string? Fold(string s) => s.Trim().ToLowerInvariant()</c>: the index then holds, orders and finds the normalized
    /// values, while the record keeps the original. A condition or ordering uses the index when it applies the same function to
    /// the property: <c>Where(x => Text.Fold(x.Email) == Text.Fold(value))</c>, <c>OrderBy(x => Text.Fold(x.Name))</c>.
    /// The function must return the same result for the same text every time; changing it needs ReindexAsync
    /// (SPEC I-29 to I-32, Q-32 to Q-35). Not for <see cref="StoreBuilder{T}.IndexEach"/>.
    /// </summary>
    public Func<string, string?>? Normalize { get; init; }
}

/// <summary>Declares how a type is stored. Every mistake throws <see cref="StoreConfigurationException"/> at registration.</summary>
public sealed class StoreBuilder<T> where T : class
{
    private readonly StoreDeclaration declaration = new(typeof(T));

    internal StoreBuilder()
    {
    }

    internal StoreDeclaration Declaration => declaration;

    /// <summary>Distinguishes several types in one table; at most one of them may go without a kind.</summary>
    public StoreBuilder<T> Kind(string kind)
    {
        declaration.SetKind(kind);
        return this;
    }

    /// <summary>The properties that form the partition key.</summary>
    public StoreBuilder<T> Partition(params Expression<Func<T, object?>>[] properties)
    {
        declaration.SetPartition(properties);
        return this;
    }

    /// <summary>Puts all records into one fixed partition.</summary>
    public StoreBuilder<T> SinglePartition(string partitionKey)
    {
        declaration.SetFixedPartition(partitionKey);
        return this;
    }

    /// <summary>The properties that form the record key, unique within the partition.</summary>
    public StoreBuilder<T> Key(params Expression<Func<T, object?>>[] properties)
    {
        declaration.SetKey(properties);
        return this;
    }

    /// <summary>
    /// Stores PartitionKey and RowKey as they are instead of encoding them (SPEC K-7 to K-9), to adopt tables whose keys other
    /// code composed with characters like <c>|</c> or <c>:</c>. A key of one property is its text; several properties need
    /// <see cref="PartitionFormat"/> or <see cref="KeyFormat"/>. Keys order as their text does. Not together with
    /// <see cref="Kind"/>. Switching an existing store between encoded and raw keys is a data migration.
    /// </summary>
    public StoreBuilder<T> RawKeys()
    {
        declaration.SetRawKeys();
        return this;
    }

    /// <summary>
    /// The properties that form the raw partition key and how they are joined, in place of <see cref="Partition"/>:
    /// <c>PartitionFormat("tu|{0}|{1}", x =&gt; x.TenantId, x =&gt; x.UserId)</c>. Places are {0}, {1} and so on, in order,
    /// with text between them; a value must not contain the text that follows its place. A place may carry a format:
    /// N or D for Guid, D with a width for int and long, a custom format for dates. Needs <see cref="RawKeys"/>.
    /// </summary>
    public StoreBuilder<T> PartitionFormat(string format, params Expression<Func<T, object?>>[] properties)
    {
        declaration.SetPartitionFormat(format, properties);
        return this;
    }

    /// <summary>The properties that form the raw record key and how they are joined, in place of <see cref="Key"/>; see <see cref="PartitionFormat"/>.</summary>
    public StoreBuilder<T> KeyFormat(string format, params Expression<Func<T, object?>>[] properties)
    {
        declaration.SetKeyFormat(format, properties);
        return this;
    }

    /// <summary>
    /// Confines the store to its partitions, so that other stores and rows of other code can share the table (SPEC K-10,
    /// K-11): queries over all partitions, ReindexAsync and writes never read or touch rows outside. Without
    /// <paramref name="partitionPrefix"/> these are the partition of <see cref="SinglePartition"/> or those that start with
    /// the fixed text at the beginning of <see cref="PartitionFormat"/>; with it, those whose raw key starts with it.
    /// </summary>
    public StoreBuilder<T> ConfineToPartitions(string? partitionPrefix = null)
    {
        declaration.Confine(partitionPrefix);
        return this;
    }

    /// <summary>
    /// An index for conditions and ordering within a partition. The name defaults to the property name. Several properties
    /// are given as <c>x => new { x.A, x.B }</c>: the index orders by them one after another, and its name defaults to their
    /// names joined by <c>_</c> (SPEC I-18).
    /// </summary>
    public StoreBuilder<T> Index(Expression<Func<T, object?>> property, bool descending = false, string? name = null)
    {
        declaration.AddIndex(property, IndexKind.Ordered, descending, null, name);
        return this;
    }

    /// <summary>
    /// An index with more choices: descending values, descending keys for records with the same value, or
    /// <see cref="IndexScope.Global"/> for conditions and ordering in <see cref="IStore{T}.QueryAllPartitions"/> (SPEC I-18, I-25, Q-18).
    /// Several properties are given as <c>x => new { x.A, x.B }</c>.
    /// </summary>
    public StoreBuilder<T> Index(Expression<Func<T, object?>> property, IndexOptions options)
    {
        declaration.AddIndex(property, options, isEach: false);
        return this;
    }

    /// <summary>
    /// An index with one entry per distinct element of a collection property, for conditions like
    /// <c>x => x.Tags.Contains("a")</c>. A record may have at most 40 distinct elements (SPEC I-22 to I-24).
    /// The name defaults to the property name.
    /// </summary>
    public StoreBuilder<T> IndexEach<TElement>(Expression<Func<T, IEnumerable<TElement>?>> elements, IndexOptions? options = null)
    {
        declaration.AddIndex(elements, options ?? new IndexOptions(), isEach: true);
        return this;
    }

    /// <summary>
    /// A unique index; null values are exempt. <paramref name="normalize"/> is applied to string values before
    /// comparing, also in FindByUniqueAsync. The name defaults to the property name. Several properties are given as
    /// <c>x => new { x.A, x.B }</c>: their combination is unique, and a record with null in one of them is exempt (SPEC I-17).
    /// </summary>
    public StoreBuilder<T> UniqueIndex(Expression<Func<T, object?>> property, IndexScope scope = IndexScope.Partition, Func<string, string?>? normalize = null, string? name = null)
    {
        declaration.AddIndex(property, scope == IndexScope.Global ? IndexKind.UniqueInTable : IndexKind.UniqueInPartition, false, normalize, name);
        return this;
    }

    /// <summary>
    /// Records when each record is created and indexes it, for <see cref="IStoreQuery{T}.NewestFirst"/> and
    /// LatestAsync. The type needs no date property. With <paramref name="acrossPartitions"/> also for the table as
    /// a whole, at the cost of one more write when a record is created or deleted (SPEC section N).
    /// </summary>
    public StoreBuilder<T> TrackAdded(bool acrossPartitions = false)
    {
        declaration.TrackAdded(acrossPartitions);
        return this;
    }

    /// <summary>
    /// Lets units of work on this table exceed one batch of 100 row operations: larger ones are recorded in a journal and
    /// applied in several batches, all or nothing (SPEC U-8 and following). It holds for every type of the table. The price:
    /// every write to the table carries one more row operation, every read within a partition costs one more point read, and a
    /// single batch holds 98 operations. Declare it in every app that writes to the table before the first large unit of work.
    /// </summary>
    public StoreBuilder<T> LargeUnitsOfWork()
    {
        declaration.UseLargeUnits();
        return this;
    }

    /// <summary>Stores a property in a column of another name.</summary>
    public StoreBuilder<T> Column(Expression<Func<T, object?>> property, string columnName)
    {
        declaration.SetColumn(property, columnName);
        return this;
    }

    /// <summary>Does not store a property; it has its default value when read.</summary>
    public StoreBuilder<T> Ignore(Expression<Func<T, object?>> property)
    {
        declaration.Ignore(property);
        return this;
    }

    /// <summary>
    /// Stores a property with a built-in encoding instead of that of SPEC M-2, e.g. an enum as int for tables that other code
    /// writes too. Combines with <see cref="Column(Expression{Func{T, object}}, string)"/> (SPEC M-11, M-12).
    /// </summary>
    public StoreBuilder<T> Column(Expression<Func<T, object?>> property, ColumnEncoding encoding)
    {
        declaration.SetEncoding(property, ColumnSpec.Of(encoding));
        return this;
    }

    /// <summary>
    /// Like <see cref="TrackAdded"/>, but the creation time is the value of <paramref name="addedAt"/>, a
    /// <see cref="DateTimeOffset"/> or <see cref="DateTime"/> property, instead of the clock: an import keeps the original order.
    /// AddedAt follows the property when it changes; a null value comes last (SPEC N-11 to N-14).
    /// </summary>
    public StoreBuilder<T> TrackAddedAt(Expression<Func<T, object?>> addedAt, bool acrossPartitions = false)
    {
        declaration.TrackAddedFrom(addedAt, acrossPartitions);
        return this;
    }

    /// <summary>
    /// Stores a property through a codec of the app, in a column of one of the native types (SPEC M-11, M-13). Not for key,
    /// partition and file properties.
    /// </summary>
    public StoreBuilder<T> Column<TValue, TColumn>(Expression<Func<T, object?>> property, IColumnCodec<TValue, TColumn> codec)
        where TValue : notnull
        where TColumn : notnull
    {
        declaration.SetEncoding(property, ColumnSpec.Of(codec));
        return this;
    }

    /// <summary>
    /// Records expire at the value of <paramref name="property"/>, a <see cref="DateTimeOffset"/> or <see cref="DateTime"/> property;
    /// null: never, or as <see cref="ExpireAfter"/> says. From that instant on they are invisible, and
    /// <see cref="IExpiredRecords.PurgeAsync(CancellationToken)"/> removes them (SPEC section E).
    /// </summary>
    public StoreBuilder<T> ExpiresAt(Expression<Func<T, object?>> property)
    {
        declaration.ExpiresAt(property);
        return this;
    }

    /// <summary>
    /// Like <see cref="ExpiresAt(Expression{Func{T, object}})"/>, with choices: <c>ExpiresAt(x => x.ExpiresAtUtc, o => o.PurgeByScan())</c>
    /// (SPEC E-10).
    /// </summary>
    public StoreBuilder<T> ExpiresAt(Expression<Func<T, object?>> property, Action<ExpiryOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new ExpiryOptions();
        configure(options);
        declaration.ExpiresAt(property, options);
        return this;
    }

    /// <summary>
    /// Stores a property that M-2 stores as JSON with these options instead of <see cref="SentinelStorageOptions.JsonOptions"/>,
    /// e.g. a nested object as one JSON document column in PascalCase (SPEC M-14).
    /// </summary>
    public StoreBuilder<T> Json(Expression<Func<T, object?>> property, System.Text.Json.JsonSerializerOptions options)
    {
        declaration.SetEncoding(property, ColumnSpec.OfJson(options));
        return this;
    }

    /// <summary>
    /// Records expire <paramref name="lifetime"/> after the value of <paramref name="from"/>, a date property, or, without one or
    /// where it is null, after their last write. Where <see cref="ExpiresAt(Expression{Func{T, object}})"/> gives a time, that one counts (SPEC section E).
    /// </summary>
    public StoreBuilder<T> ExpireAfter(TimeSpan lifetime, Expression<Func<T, object?>>? from = null)
    {
        declaration.ExpireAfter(lifetime, from);
        return this;
    }
}
