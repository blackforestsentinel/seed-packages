using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>What the migrations of one app instance do, and which ran.</summary>
public sealed class MigrationScript
{
    private readonly Dictionary<string, Func<IMigrationContext, CancellationToken, Task>> steps = [];

    /// <summary>Ids of the migrations started, in order.</summary>
    public List<string> Started { get; } = [];

    public MigrationScript On(string id, Func<IMigrationContext, CancellationToken, Task> step)
    {
        steps[id] = step;
        return this;
    }

    public MigrationScript On(string id, Func<IMigrationContext, Task> step) => On(id, (context, _) => step(context));

    internal Task RunAsync(string id, IMigrationContext context, CancellationToken cancellationToken)
    {
        lock (Started)
        {
            Started.Add(id);
        }

        return steps.TryGetValue(id, out var step) ? step(context, cancellationToken) : Task.CompletedTask;
    }
}

/// <summary>A migration that does what the injected script says; by default nothing.</summary>
public abstract class ScriptedMigration(MigrationScript script, string id) : IMigration
{
    public string Id => id;

    public Task UpAsync(IMigrationContext context, CancellationToken cancellationToken) => script.RunAsync(id, context, cancellationToken);
}

public sealed class FirstMigration(MigrationScript script) : ScriptedMigration(script, Name)
{
    public const string Name = "2026-01-01-first";
}

public sealed class SecondMigration(MigrationScript script) : ScriptedMigration(script, Name)
{
    public const string Name = "2026-01-02-second";
}

public sealed class ThirdMigration(MigrationScript script) : ScriptedMigration(script, Name)
{
    public const string Name = "2026-01-03-third";
}

/// <summary>Ordinal before <see cref="LowerCaseMigration"/>, by culture after it.</summary>
public sealed class UpperCaseMigration(MigrationScript script) : ScriptedMigration(script, "B-upper");

public sealed class LowerCaseMigration(MigrationScript script) : ScriptedMigration(script, "a-lower");

/// <summary>Has the id of <see cref="FirstMigration"/>.</summary>
public sealed class DuplicateMigration(MigrationScript script) : ScriptedMigration(script, FirstMigration.Name);

public sealed class EmptyIdMigration(MigrationScript script) : ScriptedMigration(script, "");
