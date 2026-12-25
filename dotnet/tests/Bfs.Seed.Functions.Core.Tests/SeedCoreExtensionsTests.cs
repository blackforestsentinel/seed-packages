using Microsoft.ApplicationInsights.WorkerService;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bfs.Seed.Functions.Core.Tests;

public class SeedCoreExtensionsTests
{
    [Fact]
    public void AddSeedCore_BindsSeedOptionsFromConfiguration()
    {
        var builder = FunctionsApplication.CreateBuilder([]);
        builder.Configuration["Seed:Project"] = "kundenportal";
        builder.Configuration["Seed:Environment"] = "dev";

        builder.AddSeedCore();

        using var provider = builder.Services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<SeedOptions>>().Value;
        Assert.Equal("kundenportal", options.Project);
        Assert.Equal("dev", options.Environment);
    }

    [Fact]
    public void RemoveApplicationInsightsDefaultRule_RemovesOnlyThatRule()
    {
        var options = new LoggerFilterOptions();
        options.Rules.Add(new LoggerFilterRule(SeedCoreExtensions.ApplicationInsightsLoggerProvider, null, LogLevel.Warning, null));
        options.Rules.Add(new LoggerFilterRule("Other", null, LogLevel.Error, null));

        SeedCoreExtensions.RemoveApplicationInsightsDefaultRule(options);

        var remaining = Assert.Single(options.Rules);
        Assert.Equal("Other", remaining.ProviderName);
    }

    [Fact]
    public void SeedHealthReport_UsesOptions()
    {
        var report = SeedHealthReport.Create(
            new SeedOptions { Project = "kundenportal", Environment = "prod" },
            typeof(SeedCoreExtensionsTests).Assembly);

        Assert.Equal(("ok", "kundenportal", "prod"), (report.Status, report.Project, report.Environment));
    }

    [Theory]
    [InlineData("System.Net.Http.HttpClient.Orders.ClientHandler", false)]
    [InlineData("Azure.Core", false)]
    [InlineData("Azure.Identity", false)]
    [InlineData("Microsoft.AspNetCore.Hosting.Diagnostics", false)]
    [InlineData("Microsoft.EntityFrameworkCore.Database.Command", false)]
    [InlineData("Microsoft.Hosting.Lifetime", false)]
    [InlineData("Polly", false)]
    [InlineData("Microsoft.EntityFrameworkCore.Migrations", true)]
    [InlineData("AzureOrders.Import", true)]
    [InlineData("Api.Orders.OrderFunctions", true)]
    public async Task AddSeedCore_LibrariesLogFromWarning_OwnCodeFromInformation(string category, bool information)
    {
        await using var provider = Build(_ => { });
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(category);

        Assert.Equal(information, logger.IsEnabled(LogLevel.Information));
        Assert.True(logger.IsEnabled(LogLevel.Warning));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddSeedCore_FilterInProgram_Wins(bool before)
    {
        await using var provider = Build(b => b.Logging.AddFilter("Polly", LogLevel.Information), before);
        var factory = provider.GetRequiredService<ILoggerFactory>();

        Assert.True(factory.CreateLogger("Polly").IsEnabled(LogLevel.Information));
        Assert.False(factory.CreateLogger("Azure.Core").IsEnabled(LogLevel.Information));
    }

    [Fact]
    public async Task AddSeedCore_LevelInConfiguration_Wins()
    {
        await using var provider = Build(b => b.Configuration["Logging:LogLevel:System.Net.Http.HttpClient"] = "Information");
        var factory = provider.GetRequiredService<ILoggerFactory>();

        Assert.True(factory.CreateLogger("System.Net.Http.HttpClient.Orders").IsEnabled(LogLevel.Information));
    }

    [Fact]
    public async Task AddSeedCore_PerformanceCounters_OffUnlessProjectWantsThem()
    {
        await using var off = Build(_ => { });
        await using var on = Build(b => b.Services.Configure<ApplicationInsightsServiceOptions>(o => o.EnablePerformanceCounterCollectionModule = true), before: false);

        Assert.False(off.GetRequiredService<IOptions<ApplicationInsightsServiceOptions>>().Value.EnablePerformanceCounterCollectionModule);
        Assert.True(on.GetRequiredService<IOptions<ApplicationInsightsServiceOptions>>().Value.EnablePerformanceCounterCollectionModule);
    }

    private static ServiceProvider Build(Action<FunctionsApplicationBuilder> configure, bool before = true)
    {
        var builder = FunctionsApplication.CreateBuilder([]);
        // Ein Anbieter, der alles annimmt: IsEnabled hängt dann nur an den Regeln.
        builder.Logging.ClearProviders().AddProvider(new AcceptingProvider());
        if (before)
        {
            configure(builder);
        }

        builder.AddSeedCore();
        if (!before)
        {
            configure(builder);
        }

        return builder.Services.BuildServiceProvider();
    }

    private sealed class AcceptingProvider : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
        }

        public void Dispose()
        {
        }
    }
}
