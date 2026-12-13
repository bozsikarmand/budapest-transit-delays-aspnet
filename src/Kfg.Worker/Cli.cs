using System.Globalization;
using System.Text;
using Kfg.Core.Data;
using Kfg.Core.Demo;
using Kfg.Core.Jobs;
using Kfg.Core.Notify;

namespace Kfg.Worker;

/// <summary>One-shot commands (the artisan kfg:* equivalents): Kfg.Worker &lt;command&gt; [--option value].</summary>
public static class Cli
{
    public static readonly string[] Commands =
    [
        "migrate", "fetch-rt", "parse", "watchdog", "fetch-static", "build-metrics", "build-full", "fetch-weather",
        "probe-apis", "digest", "demo", "export-samples", "set-key", "push-keys", "help",
    ];

    public static async Task<int> RunAsync(IServiceProvider sp, string command, string[] args, CancellationToken ct = default)
    {
        var o = ParseOptions(args);
        var jobs = sp.GetRequiredService<KfgJobs>();
        switch (command)
        {
            case "migrate":
                return Ok("Migraciok es seed lefutott.");
            case "fetch-rt":
                return Ok(await jobs.FetchRtAsync(ct).ConfigureAwait(false));
            case "parse":
                return Ok(jobs.Parse(Int(o, "limit", 100), o.TryGetValue("reparse", out var rp) ? long.Parse(rp!, CultureInfo.InvariantCulture) : null));
            case "watchdog":
                return Ok(await jobs.WatchdogAsync(ct).ConfigureAwait(false));
            case "fetch-static":
                return Ok(await jobs.FetchStaticAsync(ct).ConfigureAwait(false));
            case "build-metrics":
            case "build-full":
                return Ok(await jobs.BuildMetricsAsync(Day(o), command == "build-full", ct).ConfigureAwait(false));
            case "fetch-weather":
                return Ok(await jobs.FetchWeatherAsync(Int(o, "days", 3), ct).ConfigureAwait(false));
            case "probe-apis":
                return Ok(await jobs.ProbeApisAsync(ct).ConfigureAwait(false));
            case "digest":
                return Ok(await jobs.DigestAsync(ct).ConfigureAwait(false));
            case "export-samples":
                return Ok(jobs.ExportSamples(Path.GetFullPath(o.GetValueOrDefault("dir") ?? "samples")));
            case "demo":
                return await DemoAsync(sp.GetRequiredService<DemoSeeder>(), o, ct).ConfigureAwait(false);
            case "set-key":
                return SetKey(sp.GetRequiredService<KfgConfig>(), o.ContainsKey("groq"));
            case "push-keys":
                return PushKeys(sp.GetRequiredService<KfgConfig>(), o.ContainsKey("force"));
            default:
                Console.WriteLine("Parancsok: " + string.Join(", ", Commands) + "  (opcio nelkul: utemezo)");
                return command == "help" ? 0 : 1;
        }
    }

    private static int Ok(string message)
    {
        Console.WriteLine(message);
        return 0;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }

    private static async Task<int> DemoAsync(DemoSeeder seeder, Dictionary<string, string?> o, CancellationToken ct)
    {
        if (seeder.HasRealData() && !o.ContainsKey("force"))
        {
            return Fail("Az adatbazisban valodi gyujtott adat van - a demo ezt torolne. Ha biztos vagy benne: --force");
        }

        if (o.ContainsKey("clear"))
        {
            seeder.Clear();
            return Ok("A demo-adat torolve, a demo-mod kikapcsolva.");
        }

        if (o.ContainsKey("if-empty") && seeder.HasAggregates())
        {
            return Ok("Mar van aggregalt adat - a demo-betoltes kimarad.");
        }

        var days = Int(o, "days", 7);
        if (days is < 1 or > 30)
        {
            return Fail("A --days erteke 1 es 30 kozott lehet.");
        }

        await seeder.RunAsync(days, ct).ConfigureAwait(false);
        return Ok($"Demo-adat betoltve ({days} nap, szintetikus). Az utemezett gyujtes demo-modban all.\nKikapcsolas: demo --clear");
    }

    private static int SetKey(KfgConfig config, bool groq)
    {
        var name = groq ? "GROQ_API_KEY" : "BKK_API_KEY";
        Console.Write($"Add meg a {name} erteket (nem jelenik meg): ");
        var key = ReadSecret().Trim();
        if (key.Length < 10)
        {
            return Fail("Az API kulcs uresnek vagy tul rovidenek tunik.");
        }

        config.Set(name, key, secret: true);
        return Ok($"{name} tarolva (titkos, hossz: {key.Length} karakter).");
    }

    private static string ReadSecret()
    {
        if (Console.IsInputRedirected)
        {
            return Console.ReadLine() ?? "";
        }

        var sb = new StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(intercept: true);
            if (k.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return sb.ToString();
            }

            if (k.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0)
                {
                    sb.Length--;
                }
            }
            else
            {
                sb.Append(k.KeyChar);
            }
        }
    }

    private static int PushKeys(KfgConfig config, bool force)
    {
        if (!string.IsNullOrEmpty(config.Get("VAPID_PRIVATE_KEY")) && !force)
        {
            Console.Error.WriteLine("Mar van VAPID kulcs. Felulirashoz: push-keys --force");
            Console.WriteLine("A publikus kulcs: " + config.Get("VAPID_PUBLIC_KEY"));
            return 1;
        }

        var (pub, pem) = WebPushService.GenerateKeys();
        config.Set("VAPID_PUBLIC_KEY", pub);
        config.Set("VAPID_PRIVATE_KEY", pem, secret: true);
        if (string.IsNullOrEmpty(config.Get("VAPID_SUBJECT")))
        {
            config.Set("VAPID_SUBJECT", "mailto:admin@kesesfigyelo.local");
        }

        return Ok($"VAPID kulcspar elkeszult es tarolva.\nPublikus kulcs (bongeszo/szerver nyilvanos):\n{pub}\nA privat kulcs titkosan a kfg_config tablaban van (VAPID_PRIVATE_KEY).");
    }

    public static Dictionary<string, string?> ParseOptions(string[] args)
    {
        var o = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var a in args.Where(a => a.StartsWith("--", StringComparison.Ordinal)))
        {
            var eq = a.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                o[a[2..eq]] = a[(eq + 1)..];
            }
            else
            {
                o[a[2..]] = null;
            }
        }

        return o;
    }

    private static int Int(Dictionary<string, string?> o, string key, int fallback) =>
        o.TryGetValue(key, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : fallback;

    private static DateOnly? Day(Dictionary<string, string?> o) =>
        o.TryGetValue("nap", out var v) && v is not null ? DateOnly.ParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
}
