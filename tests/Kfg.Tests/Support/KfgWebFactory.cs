using Kfg.Core.Feeds;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Kfg.Tests.Support;

/// <summary>
/// The web app against the test container: environment "Testing" (no migration at start-up), the shared frozen
/// clock and the fake HTTP handler of the test (Http::fake).
/// </summary>
public sealed class KfgWebFactory(string connectionString, TimeProvider time, FakeHttpHandler http) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Kfg", connectionString);
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(time);
            services.AddHttpClient(BkkFetcher.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => http);
        });
    }
}
