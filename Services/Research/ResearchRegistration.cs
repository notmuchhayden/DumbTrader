using System.IO;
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
        services.AddSingleton<BrokerQueryCatalog>();
        services.AddSingleton<MonitoringResearch>();
        services.AddSingleton<BrokerQueryMcpService>();
        services.AddSingleton<PerformanceMarketRecorder>();
        services.AddSingleton<OFutureLiveBarStore>();
        return services;
    }
}
