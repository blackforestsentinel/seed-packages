namespace Bfs.Seed.Storage.Internal;

/// <summary>The creation time from a property (N-11) and expiry (E-1).</summary>
internal sealed partial class StoreModel
{
    /// <summary>The property whose value is the creation time; null: the clock decides (N-1).</summary>
    public PropertyModel? AddedAtProperty { get; private set; }

    /// <summary>Null if records never expire.</summary>
    public ExpiryModel? Expiry { get; private set; }

    /// <summary>E-4: the partition of the expiry rows, in the table of the records.</summary>
    public string ExpiryPartition => $"~x({Kind})";

    /// <summary>E-2: false if the record has expired at <paramref name="now"/>.</summary>
    public bool IsLive(TableRow row, DateTimeOffset now) => Expiry is null || !Expiry.IsExpired(row, now);

    public void SetTimes(PropertyModel? addedAt, ExpiryModel? expiry) => (AddedAtProperty, Expiry) = (addedAt, expiry);

    /// <summary>N-11: the creation time a record with these values has.</summary>
    public DateTimeOffset? AddedAtOf(object?[] values) => Instant(ValueOf(values, AddedAtProperty!));

    /// <summary>A date property as an instant in UTC (M-3); null for null.</summary>
    public static DateTimeOffset? Instant(object? value) => value switch
    {
        DateTimeOffset time => time.ToUniversalTime(),
        DateTime time => Utc.From(time),
        _ => null,
    };
}

/// <summary>When records expire (E-1): at the value of <paramref name="At"/>, otherwise <paramref name="Lifetime"/> after the value of <paramref name="From"/> or after the write.</summary>
internal sealed record ExpiryModel(PropertyModel? At, TimeSpan? Lifetime, PropertyModel? From)
{
    /// <summary>The expiry of the record as last written by the library.</summary>
    public const string Column = "_expires";

    /// <summary>Table Storage takes dates up to the end of 9999.</summary>
    private static readonly DateTimeOffset Latest = new(9999, 12, 31, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The expiry of a record with these values, written at <paramref name="now"/>; null: never.</summary>
    public DateTimeOffset? Compute(StoreModel model, object?[] values, DateTimeOffset now)
    {
        if (At is not null && StoreModel.Instant(model.ValueOf(values, At)) is { } at)
            return at;
        if (Lifetime is not { } lifetime)
            return null;
        var start = From is not null && StoreModel.Instant(model.ValueOf(values, From)) is { } from ? from : now;
        return start > Latest - lifetime ? Latest : start + lifetime;
    }

    /// <summary>
    /// The expiry of a row: the one the library wrote, or for rows from before it (no column) the one its properties give.
    /// A missing property column counts as null.
    /// </summary>
    public DateTimeOffset? Of(TableRow row)
    {
        if (row.Columns.TryGetValue(Column, out var stored))
            return stored is DateTimeOffset time ? time : null;
        if (At is not null && StoreModel.Instant(row.Columns.GetValueOrDefault(At.Column)) is { } at)
            return at;
        if (Lifetime is not { } lifetime || From is null || StoreModel.Instant(row.Columns.GetValueOrDefault(From.Column)) is not { } from)
            return null;
        return from > Latest - lifetime ? Latest : from + lifetime;
    }

    /// <summary>The expiry the library wrote into the row; null if it wrote none.</summary>
    public static DateTimeOffset? Stored(TableRow row) =>
        row.Columns.TryGetValue(Column, out var stored) && stored is DateTimeOffset time ? time.ToUniversalTime() : null;

    /// <summary>E-2: expired from the instant on.</summary>
    public bool IsExpired(TableRow row, DateTimeOffset now) => Of(row) is { } expiry && expiry <= now;
}
