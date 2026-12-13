using Kfg.Core;
using Kfg.Core.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Testcontainers.PostgreSql;

namespace Kfg.Tests.Support;

/// <summary>One PostgreSQL container per test run; migrations are applied once.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public string ConnectionString => container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await container.StartAsync();
        var services = new ServiceCollection().AddLogging(b => b.SetMinimumLevel(LogLevel.Warning)).AddKfgCore(ConnectionString);
        await using var sp = services.BuildServiceProvider();
        await sp.GetRequiredService<Migrator>().MigrateAsync();
    }

    public async Task DisposeAsync() => await container.DisposeAsync();
}

[CollectionDefinition(Name)]
public sealed class DbTestGroup : ICollectionFixture<PostgresFixture>
{
    public const string Name = "db";
}
