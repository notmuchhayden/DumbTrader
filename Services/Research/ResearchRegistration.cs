using System.IO;
using System.Net;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DumbTrader.Services;

internal static class ResearchRegistration
{
    internal static IServiceCollection AddMarketResearch(this IServiceCollection services)
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DumbTrader");
        services.AddSingleton(_ => new ResearchStore(Path.Combine(local, "research", "research.db")));
        services.AddSingleton(sp => new ExecutionLedgerArchive(sp.GetRequiredService<ResearchStore>()));
        services.AddSingleton<SimulationService>();
        services.AddSingleton(_ => new ResearchOptionsStore(Path.Combine(local, "research", "settings.v1.dpapi")));
        services.AddSingleton(sp => new DailyResearchMemory(sp.GetRequiredService<ResearchStore>(), Path.Combine(local, "memory")));
        services.AddSingleton(_ => new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All
        }));
        services.AddSingleton<OfficialMarketSources>();
        services.AddSingleton<MarketSourceCollector>();
        services.AddSingleton<ResearchReadService>();
        services.AddSingleton<ResearchPlanner>();
        services.AddSingleton<ResearchAnalysis>();
        services.AddSingleton<BrokerQueryCatalog>();
        services.AddSingleton<BrokerQueryMcpService>();
        services.AddSingleton<ResearchRuntime>();
        services.AddSingleton<PerformanceMarketRecorder>();
        services.AddSingleton<StrategyResearchCommands>();
        services.AddSingleton<StrategyOperationsService>();
        services.AddSingleton<StrategyOperationCommands>();
        services.AddSingleton<StrategyOperationEngine>();
        services.AddSingleton<StrategyOperationRuntime>();
        services.AddSingleton<AutomatedStrategyPlanner>();
        services.AddSingleton<LiveOrderReviewService>();
        services.AddSingleton<ExecutionReadService>();
        services.AddSingleton<LiveOrderPlanner>();
        services.AddSingleton<XingAccountQueries>();
        services.AddSingleton<XingReviewSession>();
        services.AddSingleton<XingStockReviewBroker>();
        services.AddSingleton<XingFutureReviewBroker>();
        services.AddSingleton<OFutureLiveBarStore>();
        services.AddSingleton<IStrategyWorkerFactory, IsolatedStrategyWorkerFactory>();
        services.AddSingleton<ResearchDatasetCapture>();
        services.AddSingleton(sp => new StrategyLabService(
            sp.GetRequiredService<ResearchStore>(), sp.GetRequiredService<ResearchOptionsStore>(),
            sp.GetRequiredService<StrategyCandidateRepository>(), sp.GetRequiredService<MarketReadService>(),
            sp.GetRequiredService<CodexStrategyGenerator>(), sp.GetRequiredService<IStrategyWorkerFactory>(),
            sp.GetRequiredService<ResearchDatasetCapture>(), sp.GetRequiredService<StrategyCompiler>(),
            sp.GetRequiredService<TimeProvider>(), Path.Combine(local, "research", "drafts")));
        return services;
    }
}
