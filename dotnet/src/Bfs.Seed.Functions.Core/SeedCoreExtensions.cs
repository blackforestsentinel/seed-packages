using System.Reflection;
using Microsoft.ApplicationInsights.WorkerService;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bfs.Seed.Functions.Core;

/// <summary>Registrierung der Seed-Grundausstattung.</summary>
public static class SeedCoreExtensions
{
    internal const string ApplicationInsightsLoggerProvider =
        "Microsoft.Extensions.Logging.ApplicationInsights.ApplicationInsightsLoggerProvider";

    /// <summary>
    /// Kategorien von Bibliotheken, die je Aufruf oder je Start mehrere Einträge schreiben. Sie loggen erst ab Warning;
    /// der eigene Code bleibt bei Information.
    /// </summary>
    internal static readonly string[] QuietCategories =
    [
        "Azure.Core",
        "Azure.Identity",
        "Microsoft.AspNetCore",
        "Microsoft.EntityFrameworkCore.Database.Command",
        "Microsoft.Hosting.Lifetime",
        "Polly",
        "System.Net.Http.HttpClient",
    ];

    /// <summary>
    /// Registriert Application Insights für den Worker, bindet <see cref="SeedOptions"/>
    /// an den Abschnitt <c>Seed</c> und registriert <see cref="SeedSecrets"/>. Die App startet
    /// nicht, wenn eine Function <c>[RequireCapability]</c>, <c>[RequireScope]</c>, <c>[RequireAnyRole]</c>
    /// oder <c>[AllowWithoutRole]</c> trägt und <c>UseSeedAuth()</c> fehlt.
    /// </summary>
    public static FunctionsApplicationBuilder AddSeedCore(this FunctionsApplicationBuilder builder)
    {
        builder.Services
            .AddApplicationInsightsTelemetryWorkerService()
            .ConfigureFunctionsApplicationInsights();

        // Das Application-Insights-SDK filtert per Default alles unter Warning heraus.
        // Ohne diese Regel greifen die Log-Level aus host.json und appsettings.
        builder.Services.Configure<LoggerFilterOptions>(RemoveApplicationInsightsDefaultRule);
        builder.Services.Configure<LoggerFilterOptions>(QuietLibraries);

        // Prozessor und Speicher je Minute und Instanz; bei Bedarf zeigt Azure sie an der Function App.
        builder.Services.Configure<ApplicationInsightsServiceOptions>(o => o.EnablePerformanceCounterCollectionModule = false);

        builder.Services
            .AddOptions<SeedOptions>()
            .Bind(builder.Configuration.GetSection(SeedOptions.SectionName))
            .ValidateOnStart();

        // Functions mit Attributen, die eine Anmeldung voraussetzen, nur mit Token-Prüfung. Geprüft wird
        // beim Start, wenn Program.cs UseSeedAuth() schon aufgerufen hat oder eben nicht.
        var services = builder.Services;
        builder.Services.TryAddSingleton(new SeedFunctionAssemblies([.. new[] { Assembly.GetEntryAssembly() }.OfType<Assembly>()]));
        builder.Services.AddSingleton<IValidateOptions<SeedOptions>>(sp => new SeedAuthUsageValidation(
            services, sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<SeedFunctionAssemblies>()));

        // SeedSecrets und die Prüfung beim Start auf Platzhalter und nicht aufgelöste Referenzen.
        builder.Services.AddSeedSecrets();

        return builder;
    }

    internal static void RemoveApplicationInsightsDefaultRule(LoggerFilterOptions options)
    {
        var rule = options.Rules.FirstOrDefault(r => r.ProviderName == ApplicationInsightsLoggerProvider);
        if (rule is not null)
        {
            options.Rules.Remove(rule);
        }
    }

    /// <summary>
    /// Stellt die Regeln an den Anfang: Bei gleicher Kategorie gewinnt die spätere, also jede aus der
    /// Konfiguration oder aus Program.cs, gleich ob vor oder nach AddSeedCore().
    /// </summary>
    internal static void QuietLibraries(LoggerFilterOptions options)
    {
        for (var i = 0; i < QuietCategories.Length; i++)
        {
            options.Rules.Insert(i, new LoggerFilterRule(null, QuietCategories[i], LogLevel.Warning, null));
        }
    }
}
