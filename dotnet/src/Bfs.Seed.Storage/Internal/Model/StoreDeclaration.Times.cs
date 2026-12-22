using System.Linq.Expressions;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Declarations about time: the creation time from a property (N-11) and expiry (E-1).</summary>
internal sealed partial class StoreDeclaration
{
    /// <summary>The longest lifetime: any longer one is a mistake, and the sum with a date must stay a date.</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(365 * 1000);

    private string? addedAtProperty;
    private string? expiresAtProperty;
    private bool purgesByScan;
    private TimeSpan? lifetime;
    private string? lifetimeFrom;
    private bool declaresLifetime;

    public void TrackAddedFrom(LambdaExpression property, bool acrossPartitions)
    {
        var name = PropertyName(property);
        if (addedAtProperty is not null)
            throw Invalid("the property of TrackAdded is declared twice");
        addedAtProperty = name;
        TrackAdded(acrossPartitions);
    }

    public void ExpiresAt(LambdaExpression property, ExpiryOptions? options = null)
    {
        var name = PropertyName(property);
        if (expiresAtProperty is not null)
            throw Invalid("ExpiresAt is declared twice");
        expiresAtProperty = name;
        purgesByScan = options is { IsPurgedByScan: true };
    }

    public void ExpireAfter(TimeSpan value, LambdaExpression? from)
    {
        if (declaresLifetime)
            throw Invalid("ExpireAfter is declared twice");
        if (value <= TimeSpan.Zero || value > MaxLifetime)
            throw Invalid($"the lifetime {value} of ExpireAfter is not positive or longer than 1,000 years");
        lifetimeFrom = from is null ? null : PropertyName(from);
        lifetime = value;
        declaresLifetime = true;
    }

    private StoreModel BuildTimes(StoreModel model, List<PropertyModel> properties)
    {
        var addedAt = addedAtProperty is null ? null : DateProperty(properties, addedAtProperty, "TrackAdded");
        var at = expiresAtProperty is null ? null : DateProperty(properties, expiresAtProperty, "ExpiresAt");
        var from = lifetimeFrom is null ? null : DateProperty(properties, lifetimeFrom, "ExpireAfter");
        if (purgesByScan && declaresLifetime)
            throw Invalid("PurgeByScan finds records by the property of ExpiresAt; it cannot be combined with ExpireAfter");
        model.SetTimes(addedAt, at is null && lifetime is null ? null : new ExpiryModel(at, lifetime, from, purgesByScan));
        return model;
    }

    private PropertyModel DateProperty(List<PropertyModel> properties, string name, string use)
    {
        var property = properties.FirstOrDefault(p => p.Name == name)
            ?? throw Invalid($"{name} is used by {use} but is not stored");
        if (property.ValueType != typeof(DateTimeOffset) && property.ValueType != typeof(DateTime))
            throw Invalid($"{name} of type {property.DeclaredType.Name} cannot be used by {use}; it needs a DateTimeOffset or DateTime");
        return property;
    }
}
