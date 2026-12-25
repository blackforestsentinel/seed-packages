using System.Globalization;

namespace Bfs.Seed.Analyzers;

/// <summary>
/// Kleinster Abstand zwischen zwei Läufen eines Zeitplans aus <c>[TimerTrigger]</c>: NCRONTAB mit
/// fünf oder sechs Feldern oder ein TimeSpan.
/// </summary>
/// <remarks>
/// Nachgebaut statt NCrontab eingebunden: Ein Analyzer müsste jede Abhängigkeit selbst mitliefern.
/// Die Tests vergleichen das Ergebnis mit NCrontab, das der Functions-Host verwendet.
/// </remarks>
internal static class TimerSchedule
{
    private const int SecondsPerDay = 24 * 60 * 60;

    private static readonly string[] MonthNames =
        ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];

    private static readonly string[] DayNames = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

    /// <summary>
    /// Liest den Zeitplan. <c>false</c>, wenn er sich nicht lesen lässt, etwa bei <c>%Einstellung%</c>.
    /// <paramref name="shortestGap"/> ist <see cref="TimeSpan.MaxValue"/>, wenn er nie zweimal läuft.
    /// </summary>
    public static bool TryGetShortestGap(string? schedule, out TimeSpan shortestGap)
    {
        shortestGap = default;
        if (string.IsNullOrWhiteSpace(schedule))
        {
            return false;
        }

        var fields = schedule!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length == 1)
        {
            // Wie der Host: "24:00:00" sind 24 Tage, "1.00:00:00" ist einer.
            return schedule.Contains(':')
                && TimeSpan.TryParse(schedule, CultureInfo.InvariantCulture, out shortestGap)
                && shortestGap > TimeSpan.Zero;
        }

        if (fields.Length is not (5 or 6))
        {
            return false;
        }

        // Ohne Sekundenfeld läuft der Zeitplan zur Sekunde 0.
        var offset = fields.Length - 5;
        var seconds = offset == 0 ? [0] : Parse(fields[0], 0, 59, null);
        var minutes = Parse(fields[offset], 0, 59, null);
        var hours = Parse(fields[offset + 1], 0, 23, null);
        var days = Parse(fields[offset + 2], 1, 31, null);
        var months = Parse(fields[offset + 3], 1, 12, MonthNames);
        var weekdays = Parse(fields[offset + 4], 0, 6, DayNames);
        if (seconds is null || minutes is null || hours is null || days is null || months is null || weekdays is null)
        {
            return false;
        }

        shortestGap = ShortestGap(seconds, minutes, hours, ShortestDayGap(days, months, weekdays));
        return true;
    }

    private static TimeSpan ShortestGap(SortedSet<int> seconds, SortedSet<int> minutes, SortedSet<int> hours, int? dayGap)
    {
        if (dayGap is null)
        {
            return TimeSpan.MaxValue;
        }

        int? first = null;
        var last = 0;
        var gap = long.MaxValue;
        foreach (var hour in hours)
        {
            foreach (var minute in minutes)
            {
                foreach (var second in seconds)
                {
                    var time = (((hour * 60) + minute) * 60) + second;
                    if (first is null)
                    {
                        first = time;
                    }
                    else
                    {
                        gap = Math.Min(gap, time - last);
                    }

                    last = time;
                }
            }
        }

        // Vom letzten Lauf eines Tages zum ersten des nächsten Tages, an dem der Zeitplan gilt.
        if (dayGap != int.MaxValue)
        {
            gap = Math.Min(gap, ((long)dayGap.Value * SecondsPerDay) - last + first!.Value);
        }

        return gap == long.MaxValue ? TimeSpan.MaxValue : TimeSpan.FromSeconds(gap);
    }

    /// <summary>Kleinster Abstand in Tagen; <c>null</c>, wenn kein Tag passt (etwa der 31. Februar).</summary>
    private static int? ShortestDayGap(SortedSet<int> days, SortedSet<int> months, SortedSet<int> weekdays)
    {
        // 28 Jahre: Danach wiederholen sich Wochentage und Schaltjahre (bis 2099).
        var date = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = date.AddYears(28);
        int? previous = null;
        var gap = int.MaxValue;
        for (var index = 0; date < end; index++, date = date.AddDays(1))
        {
            // Tag und Wochentag müssen beide passen, anders als bei cron unter Unix.
            if (!months.Contains(date.Month) || !days.Contains(date.Day) || !weekdays.Contains((int)date.DayOfWeek))
            {
                continue;
            }

            if (previous is not null)
            {
                gap = Math.Min(gap, index - previous.Value);
                if (gap == 1)
                {
                    return 1;
                }
            }

            previous = index;
        }

        return previous is null ? null : gap;
    }

    /// <summary>Ein Feld: Liste aus <c>*</c>, Wert oder Bereich, je mit optionaler Schrittweite.</summary>
    private static SortedSet<int>? Parse(string field, int minimum, int maximum, string[]? names)
    {
        var values = new SortedSet<int>();
        foreach (var part in field.Split(','))
        {
            var step = 1;
            var range = part;
            var slash = part.IndexOf('/');
            if (slash >= 0)
            {
                if (!TryNumber(part.Substring(slash + 1), out step))
                {
                    return null;
                }

                // NCrontab liest /0 wie /1.
                step = Math.Max(step, 1);
                range = part.Substring(0, slash);
            }

            int from, to;
            var dash = range.IndexOf('-');
            if (range == "*")
            {
                (from, to) = (minimum, maximum);
            }
            else if (dash > 0)
            {
                if (!TryValue(range.Substring(0, dash), names, minimum, out from) || !TryValue(range.Substring(dash + 1), names, minimum, out to))
                {
                    return null;
                }

                // NCrontab vertauscht die Grenzen, statt über das Ende hinaus zu zählen.
                if (from > to)
                {
                    (from, to) = (to, from);
                }
            }
            else
            {
                if (!TryValue(range, names, minimum, out from))
                {
                    return null;
                }

                to = slash >= 0 ? maximum : from;
            }

            if (from < minimum || to > maximum)
            {
                return null;
            }

            for (var value = from; value <= to; value += step)
            {
                values.Add(value);
            }
        }

        return values;
    }

    private static bool TryValue(string text, string[]? names, int minimum, out int value)
    {
        if (TryNumber(text, out value))
        {
            return true;
        }

        var index = names is null || text.Length < 3
            ? -1
            : Array.FindIndex(names, name => name.StartsWith(text, StringComparison.OrdinalIgnoreCase));
        value = index + minimum;
        return index >= 0;
    }

    private static bool TryNumber(string text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
