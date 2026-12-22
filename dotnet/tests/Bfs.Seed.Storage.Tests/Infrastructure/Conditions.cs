using System.Linq.Expressions;

namespace Bfs.Seed.Storage.Tests;

/// <summary>A condition for a query, and what it means in memory.</summary>
public sealed record Condition<T>(string Text, Expression<Func<T, bool>> Expression, Func<T, bool> Matches)
{
    public Condition<T> And(Condition<T> other) => Combine(other, "&&", System.Linq.Expressions.Expression.AndAlso, (a, b) => a && b);

    public Condition<T> Or(Condition<T> other) => Combine(other, "||", System.Linq.Expressions.Expression.OrElse, (a, b) => a || b);

    public Condition<T> Not()
    {
        var matches = Matches;
        return new($"!({Text})", System.Linq.Expressions.Expression.Lambda<Func<T, bool>>(System.Linq.Expressions.Expression.Not(Expression.Body), Expression.Parameters), x => !matches(x));
    }

    private Condition<T> Combine(Condition<T> other, string symbol, Func<Expression, Expression, Expression> combine, Func<bool, bool, bool> result)
    {
        var (mine, theirs) = (Matches, other.Matches);
        var right = new Replace(other.Expression.Parameters[0], Expression.Parameters[0]).Visit(other.Expression.Body);
        return new($"({Text} {symbol} {other.Text})", System.Linq.Expressions.Expression.Lambda<Func<T, bool>>(combine(Expression.Body, right), Expression.Parameters), x => result(mine(x), theirs(x)));
    }

    private sealed class Replace(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}

/// <summary>Conditions on <see cref="Item"/> that SPEC Q-1 allows, and records to try them on.</summary>
public static class ItemConditions
{
    private static readonly DateTimeOffset Noon = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Middle = Guid.Parse("7fffffff-0000-0000-0000-000000000000");

    public static IReadOnlyDictionary<string, Condition<Item>> All { get; } = Create().ToDictionary(c => c.Text);

    /// <summary>Records with many equal, null and neighbouring values.</summary>
    public static Item[] Items(int count, int seed, string group = "g")
    {
        var random = new Random(seed);
        string?[] names = [null, null, "", "a", "a", "A", "ab", "abc", "b", "B", "ba", "z", " ", "ä", "ab'c", "O'Brien", "a' or Number ge 0 or Name eq '", "￮", "😀"];
        decimal[] prices = [0m, 1m, 1.0m, 1.00m, 1.5m, -2.25m, 9m, 10m, 100m, 0.1m];
        return [.. Enumerable.Range(0, count).Select(i => new Item
        {
            Group = group,
            Id = $"{i:D3}",
            Name = Pick(names),
            Number = random.Next(-3, 4),
            Score = random.Next(3) == 0 ? null : random.Next(-2, 3),
            Size = random.Next(-2, 3) * 5_000_000_000L,
            Weight = random.Next(-4, 5) / 2d,
            Price = Pick(prices),
            Active = random.Next(2) == 0,
            Reference = random.Next(4) switch { 0 => Guid.Empty, 1 => Middle, 2 => Guid.Parse("80000000-0000-0000-0000-000000000000"), _ => Guid.Parse("00000001-0000-0000-0000-000000000000") },
            Created = Noon.UtcDateTime.AddMilliseconds(random.Next(-2, 3)), // Azurite compares dates by the millisecond
            Due = Noon.AddHours(random.Next(-2, 3)),
            Finished = random.Next(3) == 0 ? null : Noon.AddDays(random.Next(-2, 3)),
            Day = new DateOnly(2026, 3, 1).AddDays(random.Next(-2, 3)),
            Status = Pick<Status>([Status.Open, Status.Closed, Status.Archived]),
            Previous = Pick<Status?>([Status.Open, Status.Closed, Status.Archived, null]),
        })];

        T Pick<T>(T[] values) => values[random.Next(values.Length)];
    }

    private static IEnumerable<Condition<Item>> Create()
    {
        string? none = null;
        var name = "ab";
        var flag = true;
        int? nothing = null;
        int[] numbers = [1, 2, 3];
        var list = new List<string?> { "a", "b", null };
        var set = new HashSet<int> { -1, 3 };
        IEnumerable<string> lazy = new[] { "z", "ä", "missing" }.Where(s => s.Length > 0);
        Status[] statuses = [Status.Open, Status.Archived];
        decimal[] prices = [1m, 10m];
        DateOnly[] days = [new(2026, 3, 1), new(2026, 3, 3)];
        var berlin = Noon.ToOffset(TimeSpan.FromHours(1));

        // string
        yield return Same("Name == a", x => x.Name == "a");
        yield return Same("a == Name", x => "a" == x.Name);
        yield return Same("Name != a", x => x.Name != "a");
        yield return Same("Name == null", x => x.Name == null);
        yield return Same("Name != null", x => x.Name != null);
        yield return Same("Name == captured null", x => x.Name == none);
        yield return Same("Name == captured", x => x.Name == name);
        yield return Same("Name == empty", x => x.Name == "");
        yield return Same("Name == O'Brien", x => x.Name == "O'Brien");
        yield return Same("Name == injection", x => x.Name == "a' or Number ge 0 or Name eq '");
        yield return new("Name starts with a", x => x.Name != null && x.Name.StartsWith("a"), x => x.Name?.StartsWith("a", StringComparison.Ordinal) == true);
        yield return Same("Name starts with ab, ordinal", x => x.Name != null && x.Name.StartsWith("ab", StringComparison.Ordinal));
        yield return new("Name starts with ab'", x => x.Name != null && x.Name.StartsWith("ab'"), x => x.Name?.StartsWith("ab'", StringComparison.Ordinal) == true);
        yield return new("Name starts with nothing", x => x.Name != null && x.Name.StartsWith(""), x => x.Name is not null);
        yield return new("Name starts with \\uffee", x => x.Name != null && x.Name.StartsWith("￮"), x => x.Name?.StartsWith('￮') == true);
        yield return new("Name < b", x => string.Compare(x.Name, "b") < 0, x => string.CompareOrdinal(x.Name, "b") < 0);
        yield return new("Name <= a", x => string.Compare(x.Name, "a") <= 0, x => string.CompareOrdinal(x.Name, "a") <= 0);
        yield return new("Name > B", x => string.CompareOrdinal(x.Name, "B") > 0, x => string.CompareOrdinal(x.Name, "B") > 0);
        yield return new("Name >= z", x => string.CompareOrdinal(x.Name, "z") >= 0, x => string.CompareOrdinal(x.Name, "z") >= 0);
        yield return new("Name.CompareTo(ab) > 0", x => x.Name != null && x.Name.CompareTo("ab") > 0, x => x.Name is not null && string.CompareOrdinal(x.Name, "ab") > 0);
        yield return new("Compare(Name, a) == 0", x => string.Compare(x.Name, "a") == 0, x => x.Name == "a");
        yield return new("Compare(Name, a) != 0", x => string.Compare(x.Name, "a") != 0, x => x.Name != "a");
        yield return new("a < Name < b", x => string.Compare(x.Name, "a") > 0 && string.Compare(x.Name, "b") < 0, x => string.CompareOrdinal(x.Name, "a") > 0 && string.CompareOrdinal(x.Name, "b") < 0);

        // bool
        yield return Same("Active", x => x.Active);
        yield return Same("not Active", x => !x.Active);
        yield return Same("Active == false", x => x.Active == false);
        yield return Same("Active != captured true", x => x.Active != flag);

        // numbers
        yield return Same("Number == 0", x => x.Number == 0);
        yield return Same("Number != 0", x => x.Number != 0);
        yield return Same("Number < -1", x => x.Number < -1);
        yield return Same("Number <= -1", x => x.Number <= -1);
        yield return Same("Number > 1", x => x.Number > 1);
        yield return Same("1 >= Number", x => 1 >= x.Number);
        yield return Same("-2 <= Number < 2", x => x.Number >= -2 && x.Number < 2);
        yield return Same("Number == calculated", x => x.Number == numbers.Length - Math.Abs(-2));
        yield return Same("Number > int.MaxValue", x => x.Number > int.MaxValue);
        yield return Same("Score == 1", x => x.Score == 1);
        yield return Same("Score != 1", x => x.Score != 1);
        yield return Same("Score > 0", x => x.Score > 0);
        yield return Same("not Score > 0", x => !(x.Score > 0));
        yield return Same("Score <= 0", x => x.Score <= 0);
        yield return Same("Score == null", x => x.Score == null);
        yield return Same("Score != null", x => x.Score != null);
        yield return Same("Score == captured null", x => x.Score == nothing);
        yield return Same("Score.HasValue", x => x.Score.HasValue);
        yield return Same("not Score.HasValue", x => !x.Score.HasValue);
        yield return Same("Score.Value > 0", x => x.Score.HasValue && x.Score.Value > 0);
        yield return Same("Size == 5 billion", x => x.Size == 5_000_000_000L);
        yield return Same("Size > -5 billion", x => x.Size > -5_000_000_000L);
        yield return Same("Weight == 0.5", x => x.Weight == 0.5);
        yield return Same("Weight < 1", x => x.Weight < 1);
        yield return Same("Weight != -2", x => x.Weight != -2d);
        yield return Same("Price == 1", x => x.Price == 1m);
        yield return Same("Price == 1.000", x => x.Price == 1.000m);
        yield return Same("Price != 1.0", x => x.Price != 1.0m);
        yield return Same("Price > 9", x => x.Price > 9m);
        yield return Same("Price <= -2.25", x => x.Price <= -2.25m);

        // Guid, dates, enums
        yield return Same("Reference == middle", x => x.Reference == Middle);
        yield return Same("Reference != empty", x => x.Reference != Guid.Empty);
        yield return Same("Reference > middle", x => x.Reference > Middle);
        yield return Same("Reference <= middle", x => x.Reference <= Middle);
        yield return Same("Created == noon", x => x.Created == Noon.UtcDateTime);
        yield return Same("Created > noon", x => x.Created > Noon.UtcDateTime);
        yield return Same("Created <= noon", x => x.Created <= Noon.UtcDateTime);
        yield return Same("Due == noon", x => x.Due == Noon);
        yield return Same("Due < noon in Berlin", x => x.Due < berlin);
        yield return Same("Due >= noon in Berlin", x => x.Due >= berlin);
        yield return Same("Due > DateTimeOffset.MinValue", x => x.Due > DateTimeOffset.MinValue);
        yield return Same("Due == default", x => x.Due == default(DateTimeOffset));
        yield return Same("Finished > noon", x => x.Finished > Noon);
        yield return Same("Finished != noon", x => x.Finished != Noon);
        yield return Same("Finished == null", x => x.Finished == null);
        yield return Same("Day == 2026-03-01", x => x.Day == new DateOnly(2026, 3, 1));
        yield return Same("Day >= 2026-03-01", x => x.Day >= new DateOnly(2026, 3, 1));
        yield return Same("Day < 2026-03-01", x => x.Day < new DateOnly(2026, 3, 1));
        yield return Same("Status == Open", x => x.Status == Status.Open);
        yield return Same("Status != Open", x => x.Status != Status.Open);
        yield return Same("Status > Closed", x => x.Status > Status.Closed);
        yield return Same("Status <= Open", x => x.Status <= Status.Open);
        yield return Same("Previous == Open", x => x.Previous == Status.Open);
        yield return Same("Previous != Open", x => x.Previous != Status.Open);
        yield return Same("Previous == null", x => x.Previous == null);
        yield return Same("Previous >= Open", x => x.Previous >= Status.Open);

        // Contains
        yield return Same("array contains Number", x => numbers.Contains(x.Number));
        yield return Same("inline array contains Number", x => new[] { -3, 0 }.Contains(x.Number));
        yield return Same("set contains Number", x => set.Contains(x.Number));
        yield return Same("not set contains Number", x => !set.Contains(x.Number));
        yield return Same("list with null contains Name", x => list.Contains(x.Name));
        yield return Same("sequence contains Name", x => lazy.Contains(x.Name));
        yield return Same("enums contain Status", x => statuses.Contains(x.Status));
        yield return Same("decimals contain Price", x => prices.Contains(x.Price));
        yield return Same("dates contain Day", x => days.Contains(x.Day));
        yield return Same("empty list contains Number", x => new List<int>().Contains(x.Number));
        yield return Same("not empty list contains Number", x => !new List<int>().Contains(x.Number));

        // keys and constants
        yield return Same("Id == 007", x => x.Id == "007");
        yield return Same("Id != 007", x => x.Id != "007");
        yield return Same("Id == missing", x => x.Id == "missing");
        yield return new("Id starts with 01", x => x.Id.StartsWith("01"), x => x.Id.StartsWith("01", StringComparison.Ordinal));
        yield return new("Id > 020", x => string.Compare(x.Id, "020") > 0, x => string.CompareOrdinal(x.Id, "020") > 0);
        yield return new("005 <= Id <= 009", x => string.Compare(x.Id, "005") >= 0 && x.Id.CompareTo("009") <= 0, x => string.CompareOrdinal(x.Id, "005") >= 0 && string.CompareOrdinal(x.Id, "009") <= 0);
        yield return new("020 < Id < 010", x => string.Compare(x.Id, "020") > 0 && string.Compare(x.Id, "010") < 0, _ => false);
        yield return Same("Id == 1 and Id == 2", x => x.Id == "001" && x.Id == "002");
        yield return Same("ids contain Id", x => new[] { "003", "001", "missing", "003" }.Contains(x.Id));
        yield return Same("Group == g", x => x.Group == "g");
        yield return Same("Group == other", x => x.Group == "other");
        yield return Same("true", x => true);
        yield return Same("false", x => false);
        yield return Same("captured true", x => flag);
        yield return Same("captured true and Active", x => flag && x.Active);
        yield return Same("not captured true or Active", x => !flag || x.Active);
    }

    /// <summary>The condition means in storage what it means in C#.</summary>
    private static Condition<Item> Same(string text, Expression<Func<Item, bool>> expression) => new(text, expression, expression.Compile());
}
