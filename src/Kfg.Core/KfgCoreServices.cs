using Kfg.Core.Data;
using Kfg.Core.Demo;
using Kfg.Core.Feeds;
using Kfg.Core.Gtfs;
using Kfg.Core.Metrics;
using Kfg.Core.Notify;
using Kfg.Core.Time;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kfg.Core;

public static class KfgCoreServices
{
    /// <summary>Registers the database, the services and the "kfg" HTTP client.</summary>
    public static IServiceCollection AddKfgCore(this IServiceCollection services, string connectionString)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
        services.AddSingleton<KfgDb>();
        services.AddSingleton<Migrator>();
        services.AddSingleton<KfgConfig>();
        services.AddSingleton<KfgSeeder>();
        services.AddSingleton<BudapestClock>();
        services.AddSingleton<RawLog>();
        services.AddSingleton<BkkFetcher>();
        services.AddSingleton<GtfsStaticLoader>();
        services.AddSingleton<FeedParser>();
        services.AddSingleton<MetricsBuilder>();
        services.AddSingleton<IScheduledAggregateBuilder>(sp => sp.GetRequiredService<MetricsBuilder>());
        services.AddSingleton<UptimeService>();
        services.AddSingleton<NtfyNotifier>();
        services.AddSingleton<WebPushService>();
        services.AddSingleton<IWebPushBroadcaster>(sp => sp.GetRequiredService<WebPushService>());
        services.AddSingleton<NotificationFanout>();
        services.AddSingleton<DemoSeeder>();
        services.AddSingleton<Jobs.KfgJobs>();
        services.AddHttpClient(BkkFetcher.HttpClientName, c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd("budapest-transit-delays-aspnet/1.0");
            c.Timeout = TimeSpan.FromSeconds(130);
        });
        return services;
    }
}
