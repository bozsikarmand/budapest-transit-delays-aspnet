using Dapper;
using Kfg.Core;
using Kfg.Core.Data;
using Kfg.Core.Feeds;
using Kfg.Core.Metrics;
using Kfg.Core.Notify;
using Kfg.Core.Time;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Kfg.Web.Infrastructure;
using Kfg.Web.Reports;
using Npgsql;

namespace Kfg.Tests.Support;

/// <summary>
/// Base for database tests (RefreshDatabase + seed): every test starts from the migrated schema with
/// the kfg_* data tables emptied and 002_seed.sql re-applied. "Now" is frozen (Carbon::setTestNow)
/// to today 12:00 Budapest time, and the "kfg" HTTP client talks to a <see cref="FakeHttpHandler"/>.
/// </summary>
[Collection(DbTestGroup.Name)]
public abstract class DbTestBase : IDisposable
{
    private static readonly Lazy<string> SeedSql = new(() =>
    {
        var asm = typeof(KfgDb).Assembly;
        var name = asm.GetManifestResourceNames().Single(n => n.EndsWith("002_seed.sql", StringComparison.Ordinal));
        using var s = asm.GetManifestResourceStream(name)!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    });

    private readonly ServiceProvider provider;

    protected DbTestBase(PostgresFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ConnectionString = fixture.ConnectionString;
        Time = new FakeTimeProvider(BudapestNoonToday());
        var services = new ServiceCollection()
            .AddLogging(b => b.SetMinimumLevel(LogLevel.Warning))
            .AddKfgCore(fixture.ConnectionString);
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton<IDigestMailer>(Mailer);
        services.AddHttpClient(BkkFetcher.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Http);
        provider = services.BuildServiceProvider();
        ResetDatabase();
    }

    protected FakeTimeProvider Time { get; }

    protected string ConnectionString { get; }

    protected FakeHttpHandler Http { get; } = new();

    protected RecordingDigestMailer Mailer { get; } = new();

    protected DateTimeOffset Now => Time.GetUtcNow();

    /// <summary>Today in Budapest (the frozen clock).</summary>
    protected DateOnly Nap => BudapestClock.LocalDate(Now);

    protected T Get<T>() where T : notnull => provider.GetRequiredService<T>();

    /// <summary>ReportQueries outside a web request, in the given UI language.</summary>
    protected ReportQueries Reports(string locale = "hu") => new(
        Get<KfgDb>(), Get<BudapestClock>(), Get<MetricsBuilder>(), Get<UptimeService>(), Get<NtfyNotifier>(), I18n.For(locale));

    protected NpgsqlConnection Open() => Get<KfgDb>().Open();

    protected int Count(string table, string where = "true", object? param = null)
    {
        using var conn = Open();
        return conn.ExecuteScalar<int>($"select count(*)::int from {table} where {where}", param);
    }

    protected void Exec(string sql, object? param = null)
    {
        using var conn = Open();
        conn.Execute(sql, param);
    }

    protected T Scalar<T>(string sql, object? param = null)
    {
        using var conn = Open();
        return conn.ExecuteScalar<T>(sql, param)!;
    }

    protected List<T> Query<T>(string sql, object? param = null)
    {
        using var conn = Open();
        return conn.Query<T>(sql, param).AsList();
    }

    /// <summary>Inserts a kfg_rt_raw row (fetched_at = feed timestamp) and returns its id.</summary>
    protected long InsertRaw(string feedType, long feedTs, byte[]? payload, string status = "NEW") =>
        Scalar<long>(
            """
            insert into kfg_rt_raw (feed_type, fetched_at, http_status, feed_timestamp, payload, payload_bytes, parse_status)
            values (@feedType, @fetchedAt, 200, @feedTs, @payload, @bytes, @status) returning raw_id
            """,
            new { feedType, fetchedAt = DateTimeOffset.FromUnixTimeSeconds(feedTs), feedTs, payload, bytes = payload?.Length, status });

    /// <summary>Static mini GTFS route + chosen-route resolution, as the PHP setUp blocks do.</summary>
    protected void InsertRoute(string routeId, string shortName, int type, bool choose)
    {
        Exec("insert into kfg_st_route (route_id, route_short_name, route_type) values (@routeId, @shortName, @type)", new { routeId, shortName, type });
        if (choose)
        {
            Exec("update kfg_chosen_route set route_id = @routeId where route_short_name = @shortName", new { routeId, shortName });
        }
    }

    protected static DateTimeOffset BudapestNoonToday() => BudapestTime(BudapestClock.LocalDate(DateTimeOffset.UtcNow), 12);

    protected static DateTimeOffset BudapestTime(DateOnly day, int hour, int minute = 0) =>
        new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(new TimeOnly(hour, minute), DateTimeKind.Unspecified), BudapestClock.Zone));

    private void ResetDatabase()
    {
        using var conn = Open();
        conn.Execute(
            """
            do $$ begin
              execute (select 'truncate table ' || string_agg(quote_ident(tablename), ', ') || ' restart identity cascade'
                       from pg_tables where schemaname = 'public' and tablename like 'kfg\_%' and tablename <> 'kfg_schema_migrations');
            end $$;
            """);
        conn.Execute(SeedSql.Value);
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            provider.Dispose();
            Http.Dispose();
        }
    }
}
