[English](README.md) · **Magyar**

# Késésfigyelő (ASP.NET Core)

A Késésfigyelő percenként gyűjti a budapesti közösségi közlekedés valós idejű
adatait (BKK GTFS-Realtime). Megmutatja, mely vonalak késnek, mikor és hol, és ez
mennyi többletvárakozást okoz.

Ez a repó a
[budapest-transit-delays-laravel](https://github.com/bozsikarmand/budapest-transit-delays-laravel)
**ASP.NET Core-portja**. A cél a teljes funkcionális egyezés: ugyanaz a gyűjtési
logika, ugyanazok a mutatók, oldalak, URL-ek és CSV-exportok, .NET 11-en és PostgreSQL-en.

## Állapot

Fejlesztés alatt, 2026. december. Egyelőre csak helyben fut, nyilvános példány nincs.

## Technológia

| Réteg | Választás | Indok |
|---|---|---|
| Futtatókörnyezet | .NET 11, C# | Aktuális SDK, `global.json`-ban rögzítve. |
| Web | Blazor statikus szerveroldali renderelés | Szerveren renderelt HTML, mint a Blade; nincs WebSocket-kapcsolat és WebAssembly-letöltés. |
| Adatelérés | Dapper + kézzel írt SQL | A mutatók SQL-nehezek; az SQL olvasható marad és közel a Laravel-változathoz. |
| Adatbázis | PostgreSQL 17 | Csak PostgreSQL. A tömeges betöltés bináris `COPY`. |
| Migrációk | Beágyazott SQL-fájlok, induláskor futnak | Nincs szinkronban tartandó ORM-modell. |
| Háttérfeladatok | `BackgroundService`-ütemező külön workerben | A Laravel-ütemező és queue worker helyett. |
| Grafikon, térkép | Chart.js, Leaflet | Mint a Laravel-változatban. |
| CSS | Tailwind CSS 4 (önálló CLI) | Ugyanazok a stílusok. |
| Tesztek | xUnit + Testcontainers (PostgreSQL) | Valódi adatbázis ellen futnak, nem mockok ellen. |

Fordítási beállítás: a figyelmeztetések hibának számítanak, az analizátorok `latest-recommended` szinten futnak.

## Felépítés

```
src/Kfg.Core     Üzleti logika: feed letöltése és feldolgozása, statikus GTFS,
                 mutatók, értesítések (ntfy, Web Push), demóadat, feladatok, migrációk
src/Kfg.Web      Blazor-oldalak, CSV-export, AI-asszisztens, push- és nyelvi végpontok
src/Kfg.Worker   Ütemező (BackgroundService) és parancssori feladatok
tests/Kfg.Tests  Egység- és funkcionális tesztek (Testcontainers)
```

## Indítás

Előfeltétel: .NET SDK 11.0.101 vagy újabb, Docker, Node.js (csak a CSS újrafordításához).

```bash
docker compose up -d db                     # PostgreSQL: 127.0.0.1:5433

export DOTNET_ENVIRONMENT=Development ASPNETCORE_ENVIRONMENT=Development
dotnet run --project src/Kfg.Worker -- demo --days=7   # opcionális demóadat
dotnet run --project src/Kfg.Web                       # webes felület
dotnet run --project src/Kfg.Worker                    # ütemező (élő gyűjtés)
```

Mindkét alkalmazás induláskor lefuttatja a migrációkat. A kapcsolati sztring az
`appsettings.Development.json` `ConnectionStrings:Kfg` kulcsa.

Élő adathoz állítsd be a `BKK_API_KEY` környezeti változót, majd egyszer töltsd be a statikus GTFS-t:

```bash
dotnet run --project src/Kfg.Worker -- fetch-static
```

### Parancssori feladatok

`dotnet run --project src/Kfg.Worker -- <parancs> [--opcio=ertek]`

| Parancs | Feladat |
|---|---|
| `migrate` | Migrációk futtatása. |
| `fetch-rt`, `parse [--limit=N] [--reparse=ID]` | Valós idejű feedek letöltése és feldolgozása. |
| `fetch-static` | Statikus GTFS betöltése. |
| `build-metrics`, `build-full [--nap=YYYY-MM-DD]` | Aggregátumok újraépítése. |
| `fetch-weather [--days=N]`, `probe-apis`, `watchdog`, `digest` | Időjárás, API-állapot, gyűjtésfelügyelet, reggeli összefoglaló. |
| `demo [--days=N] [--if-empty] [--clear] [--force]` | Demóadat betöltése vagy törlése. |
| `export-samples [--dir=UTVONAL]` | Minta-CSV-k írása. |
| `set-key [--groq]` | A BKK- (`--groq` esetén a Groq-) API-kulcs mentése titkos beállításként, rejtett bevitellel. |
| `push-keys [--force]` | VAPID-kulcsok generálása a Web Pushhoz. |

`KFG_GYUJTES_ENABLED=false` esetén a worker ütemezés nélkül fut.

### Docker (önállóan gyűjt)

```bash
echo "BKK_API_KEY=..." > .env            # git-ignored; GROQ_API_KEY és NTFY_TOPIC opcionális
docker compose --profile app up -d --build
```

Elindul a PostgreSQL, a worker (ütemező) és a webes felület a http://127.0.0.1:8090 címen.
Mindhárom konténer `restart: unless-stopped`, így újraindítás után a gyűjtés folytatódik,
ha a Docker szolgáltatás bootkor indul.

### CSS

```bash
cd src/Kfg.Web && npm install && npm run build:css    # vagy: npm run watch:css
```

### Tesztek

```bash
dotnet test
```

A Dockernek futnia kell: a Testcontainers eldobható PostgreSQL-konténert indít.

## Eltérések a Laravel-változattól

Ezek szándékos eltérések:

1. **Napi ablak.** Egy nap budapesti éjféltől a következő budapesti éjfélig tart,
   így az óraátállítás napja 23 vagy 25 órás. A Laravel fix +24 órát használt.
2. **A nulla órás mediánok megmaradnak.** A Laravel csak SQLite-on dobta el őket,
   ezért a PostgreSQL-es viselkedés a mérvadó.
3. **Halmazalapú SQL.** Az előrejelzés, a járattérkép és a menetrendi aggregátumok
   egyetlen `INSERT … SELECT` utasítással készülnek ciklusok helyett; az eredmény azonos.
4. **A nyelvválasztás** sütiben (`kfg-locale`) tárolódik, nem a sessionben.
5. **A demóadat** rögzített magú `System.Random`-mal készül: determinisztikus, de az
   értékek eltérnek a PHP-változatétól.
6. **Az összefoglaló** magyar szövege ékezetes.
7. **Csak PostgreSQL.** A Laravel-változat SQLite-opciója nincs portolva.

## Titkok

Az API-kulcsok (BKK, Groq, VAPID privát kulcs) a `kfg_config` táblában
(`is_secret = 1`) vagy környezeti változóban vannak. Kódba és naplóba soha nem kerülnek.

## Adatforrás

BKK OpenData (GTFS és GTFS-Realtime), CC BY 4.0.
