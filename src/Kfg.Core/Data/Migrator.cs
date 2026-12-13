using System.Reflection;
using Dapper;
using Microsoft.Extensions.Logging;

namespace Kfg.Core.Data;

/// <summary>
/// Applies the embedded Data/Migrations/*.sql files in name order, once each,
/// and records them in kfg_schema_migrations. An advisory lock keeps the web
/// app and the worker from migrating at the same time.
/// </summary>
public sealed partial class Migrator(KfgDb db, ILogger<Migrator> logger)
{
    private const long LockKey = 0x4B46475F4D4947; // "KFG_MIG"

    public async Task MigrateAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await conn.ExecuteAsync("select pg_advisory_lock(@k)", new { k = LockKey });
        try
        {
            await conn.ExecuteAsync(
                "create table if not exists kfg_schema_migrations (name varchar(200) primary key, applied_at timestamptz not null default now())");
            var applied = (await conn.QueryAsync<string>("select name from kfg_schema_migrations")).ToHashSet();
            var asm = typeof(Migrator).Assembly;
            foreach (var res in asm.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            {
                var name = res[(res.IndexOf(".Migrations.", StringComparison.Ordinal) + 12)..];
                if (applied.Contains(name))
                {
                    continue;
                }

                var sql = await ReadAsync(asm, res);
                await using var tx = await conn.BeginTransactionAsync(ct);
                await conn.ExecuteAsync(sql, transaction: tx);
                await conn.ExecuteAsync("insert into kfg_schema_migrations (name) values (@name)", new { name }, tx);
                await tx.CommitAsync(ct);
                LogApplied(name);
            }
        }
        finally
        {
            await conn.ExecuteAsync("select pg_advisory_unlock(@k)", new { k = LockKey });
        }
    }

    private static async Task<string> ReadAsync(Assembly asm, string res)
    {
        await using var s = asm.GetManifestResourceStream(res)!;
        using var r = new StreamReader(s);
        return await r.ReadToEndAsync();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied migration {Name}")]
    private partial void LogApplied(string name);
}
