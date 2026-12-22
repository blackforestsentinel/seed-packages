using System.Collections;

namespace Bfs.Seed.Storage.Tests;

/// <summary>Assertions that say what was expected and why, for readers who do not see the test.</summary>
public static class Check
{
    public static void Equal<T>(T expected, T actual, string because) =>
        Assert.True(EqualityComparer<T>.Default.Equals(expected, actual), $"{because}{Environment.NewLine}Expected: {Show(expected)}{Environment.NewLine}Actual:   {Show(actual)}");

    public static void Sequence<T>(IEnumerable<T> expected, IEnumerable<T> actual, string because)
    {
        T[] want = [.. expected], got = [.. actual];
        if (want.SequenceEqual(got))
        {
            return;
        }

        var missing = want.Except(got).ToArray();
        var extra = got.Except(want).ToArray();
        var hint = missing.Length + extra.Length > 0 ? $"Missing: {Show(missing)}{Environment.NewLine}Unexpected: {Show(extra)}"
            : want.Length == got.Length ? "Same elements, wrong order."
            : "Some elements appear more than once.";
        Assert.Fail($"{because}{Environment.NewLine}{hint}{Environment.NewLine}Expected ({want.Length}): {Show(want)}{Environment.NewLine}Actual ({got.Length}):   {Show(got)}");
    }

    public static T NotNull<T>(T? value, string because) where T : class
    {
        Assert.True(value is not null, because);
        return value!;
    }

    public static void Null(object? value, string because) => Assert.True(value is null, $"{because}{Environment.NewLine}Expected: null{Environment.NewLine}Actual:   {Show(value)}");

    public static void Contains(string part, string text, string because) =>
        Assert.True(text.Contains(part, StringComparison.Ordinal), $"{because}{Environment.NewLine}Expected to contain: {part}{Environment.NewLine}Actual: {text}");

    /// <summary>Accepts derived exceptions; returns the exception.</summary>
    public static async Task<TException> ThrowsAsync<TException>(Func<Task> action, string because) where TException : Exception =>
        Expect<TException>(await Capture(action), because);

    public static TException Throws<TException>(Action action, string because) where TException : Exception =>
        Expect<TException>(Record.Exception(action), because);

    /// <summary>The exception of an action, or null. NotImplementedException is never swallowed.</summary>
    public static async Task<Exception?> Capture(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception e) when (e is not NotImplementedException)
        {
            return e;
        }
    }

    private static TException Expect<TException>(Exception? exception, string because) where TException : Exception
    {
        if (exception is NotImplementedException)
        {
            throw exception;
        }

        return exception as TException
            ?? throw new Xunit.Sdk.XunitException($"{because}{Environment.NewLine}Expected: {typeof(TException).Name}{Environment.NewLine}Actual:   {exception?.ToString() ?? "no exception"}");
    }

    private static string Show(object? value) => value switch
    {
        null => "null",
        string { Length: > 200 } s => $"\"{s[..80]}...\" ({s.Length} characters)",
        string s => $"\"{s}\"",
        byte[] b => $"{b.Length} bytes",
        IEnumerable e => Join(e),
        _ => value.ToString() ?? "",
    };

    private static string Join(IEnumerable values)
    {
        string[] all = [.. values.Cast<object?>().Select(Show)];
        return all.Length <= 40 ? $"[{string.Join(", ", all)}]" : $"[{string.Join(", ", all.Take(40))}, ... {all.Length} in total]";
    }
}
