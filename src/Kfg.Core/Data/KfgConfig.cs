using Dapper;

namespace Kfg.Core.Data;

/// <summary>Key–value settings in kfg_config, with environment fallbacks for secrets.</summary>
public sealed class KfgConfig(KfgDb db)
{
    public string? Get(string key, string? fallback = null)
    {
        using var conn = db.Open();
        return conn.QuerySingleOrDefault<string?>("select value from kfg_config where key = @key", new { key }) ?? fallback;
    }

    public void Set(string key, string value, bool secret = false)
    {
        using var conn = db.Open();
        conn.Execute(
            """
            insert into kfg_config (key, value, is_secret, updated_at) values (@key, @value, @secret, now())
            on conflict (key) do update set value = excluded.value, is_secret = excluded.is_secret, updated_at = now()
            """,
            new { key, value, secret });
    }

    public void Delete(string key)
    {
        using var conn = db.Open();
        conn.Execute("delete from kfg_config where key = @key", new { key });
    }

    /// <summary>configSafe(): every setting ordered by key, secret values masked as "&lt;titok&gt;".</summary>
    public IReadOnlyList<KeyValuePair<string, string?>> ListSafe()
    {
        using var conn = db.Open();
        return conn.Query<(string Key, string? Value, bool IsSecret)>("select key, value, coalesce(is_secret, false) from kfg_config order by key")
            .Select(r => new KeyValuePair<string, string?>(r.Key, r.IsSecret ? "<titok>" : r.Value))
            .ToList();
    }

    public bool IsDemo()
    {
        try
        {
            return Get("DEMO_MODE") == "1";
        }
        catch (Npgsql.NpgsqlException)
        {
            return false;
        }
    }

    public string? BkkApiKey() => NonEmpty(Get("BKK_API_KEY")) ?? NonEmpty(Environment.GetEnvironmentVariable("BKK_API_KEY"));

    public string? GroqApiKey() => NonEmpty(Get("GROQ_API_KEY")) ?? NonEmpty(Environment.GetEnvironmentVariable("GROQ_API_KEY"));

    public string? FeedUrl(string feedType) => Get("URL_" + feedType);

    /// <summary>route_id values of the monitored routes (only those already resolved from static GTFS).</summary>
    public IReadOnlyList<string> ChosenRouteIds()
    {
        using var conn = db.Open();
        return conn.Query<string>("select route_id from kfg_chosen_route where route_id is not null order by route_id").AsList();
    }

    private static string? NonEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
}
