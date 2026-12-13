**English** · [Magyar](README.hu.md)

# Budapest Transit Delays (ASP.NET Core)

Budapest Transit Delays collects the real-time data of Budapest public transport
(BKK GTFS-Realtime) every minute. It shows which lines run late, when and where,
and how much extra waiting that causes.

This repository is the **ASP.NET Core port** of
[budapest-transit-delays-laravel](https://github.com/bozsikarmand/budapest-transit-delays-laravel).
It aims at full feature parity: the same collection logic, metrics, pages, URLs
and CSV exports, on .NET 11 and PostgreSQL.

## Status

Work in progress, December 2026. Runs locally only; there is no public instance yet.

## Stack

| Layer | Choice | Reason |
|---|---|---|
| Runtime | .NET 11, C# | Current LTS-track SDK, pinned in `global.json`. |
| Web | Blazor static server-side rendering | Server-rendered HTML like Blade; no WebSocket circuit and no WebAssembly download. |
| Data access | Dapper + hand-written SQL | The metrics are SQL-heavy. SQL stays readable and close to the Laravel version. |
| Database | PostgreSQL 17 | Only PostgreSQL. Bulk loads use binary `COPY`. |
| Migrations | Embedded SQL files, run at start-up | No ORM model to keep in sync. |
| Background jobs | `BackgroundService` scheduler in a separate worker | Replaces the Laravel scheduler and queue worker. |
| Charts, map | Chart.js, Leaflet | Same as the Laravel version. |
| CSS | Tailwind CSS 4 (standalone CLI) | Same styles as the Laravel version. |
| Tests | xUnit + Testcontainers (PostgreSQL) | Tests run against a real database, not mocks. |

Build settings: warnings are errors, and the analysers run at the `latest-recommended` level.

## Project layout

```
src/Kfg.Core     Domain logic: feed fetch and parse, GTFS static loader, metrics,
                 notifications (ntfy, Web Push), demo data, jobs, migrations
src/Kfg.Web      Blazor pages, CSV export, AI assistant, push and language endpoints
src/Kfg.Worker   Scheduler (BackgroundService) and command-line tasks
tests/Kfg.Tests  Unit and feature tests (Testcontainers)
```

## Getting started

Requirements: .NET SDK 11.0.101 or later, Docker, Node.js (only to rebuild the CSS).

```bash
docker compose up -d db                     # PostgreSQL on 127.0.0.1:5433

export DOTNET_ENVIRONMENT=Development ASPNETCORE_ENVIRONMENT=Development
dotnet run --project src/Kfg.Worker -- demo --days=7   # optional demo data
dotnet run --project src/Kfg.Web                       # web UI
dotnet run --project src/Kfg.Worker                    # scheduler (live collection)
```

Both apps apply the migrations at start-up. The connection string is
`ConnectionStrings:Kfg` in `appsettings.Development.json`.

For live data, set `BKK_API_KEY` in the environment, then load the static GTFS once:

```bash
dotnet run --project src/Kfg.Worker -- fetch-static
```

### Command-line tasks

`dotnet run --project src/Kfg.Worker -- <command> [--option=value]`

| Command | Purpose |
|---|---|
| `migrate` | Apply migrations. |
| `fetch-rt`, `parse [--limit=N] [--reparse=ID]` | Fetch and parse the real-time feeds. |
| `fetch-static` | Load the static GTFS feed. |
| `build-metrics`, `build-full [--nap=YYYY-MM-DD]` | Rebuild the aggregates. |
| `fetch-weather [--days=N]`, `probe-apis`, `watchdog`, `digest` | Weather, API status, collection watchdog, morning digest. |
| `demo [--days=N] [--if-empty] [--clear] [--force]` | Load or remove demo data. |
| `export-samples [--dir=PATH]` | Write sample CSVs. |
| `set-key [--groq]` | Store the BKK (or, with `--groq`, the Groq) API key as a secret config value; hidden input. |
| `push-keys [--force]` | Generate VAPID keys for Web Push. |

Set `KFG_GYUJTES_ENABLED=false` to run the worker without the schedule.

### Docker (collects on its own)

```bash
echo "BKK_API_KEY=..." > .env            # git-ignored; GROQ_API_KEY and NTFY_TOPIC are optional
docker compose --profile app up -d --build
```

This starts PostgreSQL, the worker (scheduler) and the web UI on http://127.0.0.1:8090.
All three containers use `restart: unless-stopped`, so collection resumes after a reboot
when the Docker service starts at boot.

### CSS

```bash
cd src/Kfg.Web && npm install && npm run build:css    # or: npm run watch:css
```

### Tests

```bash
dotnet test
```

Docker must be running: Testcontainers starts a throwaway PostgreSQL container.

## Differences from the Laravel version

These differences are intentional:

1. **Day window.** A day runs from Budapest midnight to the next Budapest midnight,
   so days at a DST change last 23 or 25 hours. Laravel used a fixed +24 h window.
2. **Zero hourly medians are kept.** Laravel dropped them only on SQLite, so the
   PostgreSQL behaviour is the reference.
3. **Set-based SQL.** The forecast, trip map and scheduled aggregates are single
   `INSERT … SELECT` statements instead of loops. The results are the same.
4. **Language choice** is stored in a cookie (`kfg-locale`), not in the session.
5. **Demo data** uses a seeded `System.Random`. It is deterministic, but the values
   differ from the PHP version.
6. **Digest text** in Hungarian uses accented letters.
7. **PostgreSQL only.** The SQLite option of the Laravel version is not ported.

## Secrets

API keys (BKK, Groq, VAPID private key) are stored in the `kfg_config` table with
`is_secret = 1` or passed as environment variables. They are never written to the
code or the logs.

## Data source

BKK OpenData (GTFS and GTFS-Realtime), CC BY 4.0.
