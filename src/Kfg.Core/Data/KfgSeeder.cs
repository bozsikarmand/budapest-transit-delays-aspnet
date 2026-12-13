namespace Kfg.Core.Data;

/// <summary>Writes environment-provided settings into kfg_config (the static rows come from 002_seed.sql).</summary>
public sealed class KfgSeeder(KfgConfig config)
{
    public void SeedFromEnvironment()
    {
        if (config.Get("NTFY_TOPIC") is null)
        {
            config.Set("NTFY_TOPIC", Environment.GetEnvironmentVariable("NTFY_TOPIC") ?? "");
        }

        if (config.Get("NTFY_BASE_URL") is null)
        {
            config.Set("NTFY_BASE_URL", Environment.GetEnvironmentVariable("NTFY_BASE_URL") is { Length: > 0 } b ? b : "https://ntfy.sh");
        }

        foreach (var key in new[] { "BKK_API_KEY", "GROQ_API_KEY" })
        {
            if (Environment.GetEnvironmentVariable(key) is { Length: > 0 } v)
            {
                config.Set(key, v, secret: true);
            }
        }
    }
}
