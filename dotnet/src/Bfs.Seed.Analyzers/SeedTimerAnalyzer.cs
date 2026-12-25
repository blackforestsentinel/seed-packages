using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Bfs.Seed.Analyzers;

/// <summary>
/// SEEDCOST001 und SEEDCOST002: Eine Timer-Function, die öfter als alle 12 Stunden läuft, nennt mit
/// <c>[FrequentTimer]</c> den Grund und wer das wollte. Jeder Lauf weckt die App und schreibt Logs,
/// auch wenn niemand sie nutzt; das soll eine bewusste Entscheidung sein, kein Vorgabewert.
/// </summary>
/// <remarks>
/// Steht der Zeitplan in einer Einstellung (<c>%Name%</c>), kennt ihn der Compiler nicht. Dann ist die
/// Angabe immer nötig. Generierter Code wird mit geprüft, wie bei den Regeln zur Anmeldung.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SeedTimerAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Ab diesem Abstand braucht ein Timer keine Begründung.</summary>
    internal static readonly TimeSpan MinimumGap = TimeSpan.FromHours(12);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(SeedDiagnostics.FrequentTimerWithoutReason, SeedDiagnostics.FrequentTimerIncomplete);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var function = start.Compilation.GetTypeByMetadataName("Microsoft.Azure.Functions.Worker.FunctionAttribute");
            var timer = start.Compilation.GetTypeByMetadataName("Microsoft.Azure.Functions.Worker.TimerTriggerAttribute");

            // Ohne das Attribut (Bfs.Seed.Functions.Core fehlt oder ist älter) ließe sich der Fehler nicht beheben.
            var frequent = start.Compilation.GetTypeByMetadataName("Bfs.Seed.Functions.Core.FrequentTimerAttribute");
            if (function is not null && timer is not null && frequent is not null)
            {
                start.RegisterSymbolAction(c => AnalyzeMethod(c, function, timer, frequent), SymbolKind.Method);
            }
        });
    }

    private static void AnalyzeMethod(SymbolAnalysisContext context, INamedTypeSymbol function, INamedTypeSymbol timer, INamedTypeSymbol frequent)
    {
        var method = (IMethodSymbol)context.Symbol;
        if (method.MethodKind != MethodKind.Ordinary || method.Locations.Length == 0
            || Find(method.GetAttributes(), function) is not { } functionAttribute)
        {
            return;
        }

        var trigger = method.Parameters.Select(p => Find(p.GetAttributes(), timer)).FirstOrDefault(a => a is not null);
        if (trigger is null)
        {
            return;
        }

        var name = Text(functionAttribute) is { Length: > 0 } given ? given : method.Name;
        var reason = Find(method.GetAttributes(), frequent);
        if (reason is null)
        {
            if (Finding(trigger) is { } finding)
            {
                context.ReportDiagnostic(Diagnostic.Create(SeedDiagnostics.FrequentTimerWithoutReason, method.Locations[0], name, finding));
            }

            return;
        }

        var missing = new List<string>();
        if ((Text(reason)?.Trim().Length ?? 0) < SeedDiagnostics.MinimumJustificationLength)
        {
            missing.Add("ein Grund mit mindestens 10 Zeichen");
        }

        if (string.IsNullOrWhiteSpace(Named(reason, "RequestedBy") as string))
        {
            missing.Add("RequestedBy = \"…\" mit der Person oder dem Team, das den Takt wollte");
        }

        if (missing.Count > 0)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                SeedDiagnostics.FrequentTimerIncomplete, method.Locations[0], name, string.Join(" und ", missing)));
        }
    }

    /// <summary>Was am Timer eine Begründung verlangt; <c>null</c>, wenn nichts.</summary>
    private static string? Finding(AttributeData trigger)
    {
        var schedule = Text(trigger);
        if (!TimerSchedule.TryGetShortestGap(schedule, out var gap))
        {
            return $"hat den Zeitplan '{schedule}', dessen Takt der Build nicht lesen kann";
        }

        if (gap < MinimumGap)
        {
            return $"läuft mit '{schedule}' öfter als alle 12 Stunden (kleinster Abstand {gap.ToString("c", CultureInfo.InvariantCulture)})";
        }

        return Named(trigger, "RunOnStartup") is true ? "läuft durch RunOnStartup = true zusätzlich bei jedem Start der App" : null;
    }

    private static AttributeData? Find(ImmutableArray<AttributeData> attributes, INamedTypeSymbol type) =>
        attributes.FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, type));

    private static string? Text(AttributeData attribute) =>
        attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;

    private static object? Named(AttributeData attribute, string name) =>
        attribute.NamedArguments.FirstOrDefault(a => a.Key == name).Value.Value;
}
