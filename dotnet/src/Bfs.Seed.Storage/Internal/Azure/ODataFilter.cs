using System.Globalization;
using System.Text;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Writes filters in the query language of Table Storage.</summary>
internal static class ODataFilter
{
    public static string Render(TableFilter filter)
    {
        var text = new StringBuilder();
        Append(text, filter);
        return text.ToString();
    }

    /// <summary>The length the service limits: after URL encoding (B-3).</summary>
    public static int EncodedLength(TableFilter filter) => Uri.EscapeDataString(Render(filter)).Length;

    public static int CountComparisons(TableFilter filter) => filter switch
    {
        TableFilter.And and => and.Filters.Sum(CountComparisons),
        TableFilter.Or or => or.Filters.Sum(CountComparisons),
        _ => 1,
    };

    private static void Append(StringBuilder text, TableFilter filter)
    {
        switch (filter)
        {
            case TableFilter.And and:
                AppendJoined(text, and.Filters, " and ");
                break;
            case TableFilter.Or or:
                AppendJoined(text, or.Filters, " or ");
                break;
            case TableFilter.Compare compare:
                text.Append(compare.Column).Append(compare.Operator switch
                {
                    CompareOperator.Equal => " eq ",
                    CompareOperator.NotEqual => " ne ",
                    CompareOperator.GreaterThan => " gt ",
                    CompareOperator.GreaterThanOrEqual => " ge ",
                    CompareOperator.LessThan => " lt ",
                    _ => " le ",
                }).Append(Literal(compare.Value));
                break;
        }
    }

    private static void AppendJoined(StringBuilder text, IReadOnlyList<TableFilter> filters, string separator)
    {
        if (filters.Count == 0)
            throw new ArgumentException("A combined filter needs at least one part.");
        for (var i = 0; i < filters.Count; i++)
        {
            if (i > 0)
                text.Append(separator);
            text.Append('(');
            Append(text, filters[i]);
            text.Append(')');
        }
    }

    private static string Literal(object value) => value switch
    {
        string text => $"'{text.Replace("'", "''")}'",
        bool flag => flag ? "true" : "false",
        int number => number.ToString(CultureInfo.InvariantCulture),
        long number => number.ToString(CultureInfo.InvariantCulture) + "L",
        double number => Double(number),
        Guid guid => $"guid'{guid:D}'",
        DateTimeOffset time => $"datetime'{time.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffffffZ}'",
        byte[] bytes => $"X'{Convert.ToHexString(bytes)}'",
        _ => throw new ArgumentException($"Table Storage cannot compare with {value.GetType().Name}."),
    };

    /// <summary>Without a point or exponent the service would read an integer.</summary>
    private static string Double(double number)
    {
        var text = number.ToString("R", CultureInfo.InvariantCulture);
        return text.AsSpan().ContainsAny(".E") ? text : text + ".0";
    }
}
