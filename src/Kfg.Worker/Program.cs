using Kfg.Core;
using Kfg.Core.Data;
using Kfg.Worker;

var builder = Host.CreateApplicationBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Kfg")
    ?? throw new InvalidOperationException("ConnectionStrings:Kfg hianyzik");
builder.Services.AddKfgCore(connectionString);
builder.Services.AddHostedService<KfgScheduler>();

using var host = builder.Build();

// migrations + environment seed on every start (idempotent, advisory-locked)
await host.Services.GetRequiredService<Migrator>().MigrateAsync();
host.Services.GetRequiredService<KfgSeeder>().SeedFromEnvironment();

var command = args.FirstOrDefault(a => !a.StartsWith('-') && !a.Contains('=', StringComparison.Ordinal));
if (command is not null)
{
    return await Cli.RunAsync(host.Services, command, args);
}

await host.RunAsync();
return 0;
