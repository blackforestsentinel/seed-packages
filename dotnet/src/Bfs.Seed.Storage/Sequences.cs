namespace Bfs.Seed.Storage;

/// <summary>Consecutive values of a sequence, both ends included.</summary>
/// <param name="First">The first value.</param>
/// <param name="Last">The last value; equal to <paramref name="First"/> for a single one.</param>
public sealed record SequenceRange(long First, long Last)
{
    /// <summary>Number of values.</summary>
    public long Count => Last - First + 1;
}

/// <summary>
/// Named sequences of increasing numbers, e.g. for ids like "cust-001", safe across instances: no value is ever handed out twice.
/// Kept in <see cref="SentinelStorageOptions.CountersTable"/>. Registered by <see cref="SentinelStorageExtensions.AddSentinelStorage"/>.
/// See SPEC section R.
/// </summary>
/// <remarks>
/// Values are unique and increase in the order the calls take effect. They have no gaps as long as every call succeeds; a call
/// whose answer is lost may have used its values, so a repetition without an operation id leaves a gap. With an operation id a
/// repetition returns the same values.
/// </remarks>
public interface ISequences
{
    /// <summary>The next value: 1 for a sequence never used, otherwise one more than the last value handed out.</summary>
    /// <param name="name">The sequence; 1 to 100 characters, any characters. Per year, for example: "projects-2026".</param>
    /// <param name="operationId">With an id, repeating the call returns the value of the first call that took effect. 1 to 100 characters.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="SequenceBusyException">too much contention; no value was used</exception>
    Task<long> NextAsync(string name, string? operationId = null, CancellationToken cancellationToken = default);

    /// <summary>Hands out <paramref name="count"/> consecutive values at once, e.g. for an import.</summary>
    /// <param name="name">The sequence.</param>
    /// <param name="count">At least 1.</param>
    /// <param name="operationId">With an id, repeating the call returns the range of the first call that took effect, whatever count it asks for.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="SequenceBusyException">too much contention; no value was used</exception>
    Task<SequenceRange> ReserveAsync(string name, int count, string? operationId = null, CancellationToken cancellationToken = default);

    /// <summary>The last value handed out or set; 0 for a sequence never used. Reading uses no value.</summary>
    Task<long> GetAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Raises the sequence to <paramref name="value"/> unless it is there already, atomically: for example after importing records
    /// whose ids go up to <paramref name="value"/>, so that the next value is the one after. Never lowers it. Returns the value
    /// of the sequence afterwards. Repeating it changes nothing.
    /// </summary>
    /// <exception cref="SequenceBusyException">too much contention; nothing was changed</exception>
    Task<long> EnsureAtLeastAsync(string name, long value, CancellationToken cancellationToken = default);

    /// <summary>
    /// Forgets the operation ids of the sequence recorded before <paramref name="recordedBefore"/>; a later repetition of such a
    /// call hands out new values. Returns the number of ids removed. Call it from a timer, e.g. nightly.
    /// </summary>
    Task<int> PurgeOperationIdsAsync(string name, DateTimeOffset recordedBefore, CancellationToken cancellationToken = default);
}

/// <summary>A sequence was changed by others too often in a row; no value was used.</summary>
public sealed class SequenceBusyException(string name) : Exception($"The sequence {name} is too busy.")
{
    /// <summary>The sequence.</summary>
    public string Name { get; } = name;
}
