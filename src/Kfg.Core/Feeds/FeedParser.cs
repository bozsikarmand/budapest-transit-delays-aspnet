using Dapper;
using Kfg.Core.Data;
using Kfg.Core.Gtfs;
using Npgsql;

namespace Kfg.Core.Feeds;

/// <summary>
/// Parses NEW kfg_rt_raw rows into the kfg_rt_* tables (port of the Laravel FeedParser).
/// Each entity runs under its own savepoint, so one bad entity is skipped
/// without aborting the PostgreSQL transaction of the whole feed.
/// </summary>
public sealed class FeedParser(KfgDb db, GtfsStaticLoader staticLoader, TimeProvider time)
{
    private const long StuWindowBefore = 300;
    private const long StuWindowAfter = 1800;

    public int ParsePending(int limit = 100)
    {
        List<long> ids;
        using (var conn = db.Open())
        {
            ids = conn.Query<long>(
                "select raw_id from kfg_rt_raw where parse_status = 'NEW' and feed_type <> 'GTFS_ZIP' order by raw_id limit @limit",
                new { limit }).AsList();
        }

        foreach (var id in ids)
        {
            ParseOne(id);
        }

        return ids.Count;
    }

    public void Reparse(long rawId)
    {
        using (var conn = db.Open())
        {
            conn.Execute(
                "update kfg_rt_raw set parse_status = 'NEW', parsed_at = null, error_msg = null where raw_id = @rawId and parse_status = 'ERROR'",
                new { rawId });
        }

        ParseOne(rawId);
    }

    public void ParseOne(long rawId)
    {
        using var conn = db.Open();
        var raw = conn.QuerySingleOrDefault<RawRow>(
            "select raw_id as RawId, feed_type as FeedType, parse_status as ParseStatus, fetched_at as FetchedAt, payload as Payload from kfg_rt_raw where raw_id = @rawId",
            new { rawId });
        if (raw is null || raw.ParseStatus != "NEW")
        {
            return;
        }

        if (raw.FeedType == FeedTypes.GtfsZip)
        {
            staticLoader.LoadFromRaw(rawId);
            return;
        }

        try
        {
            using var tx = conn.BeginTransaction();
            var feed = GtfsRealtimeDecoder.DecodeFeed(raw.Payload ?? []);
            var nowEpoch = feed.Header.Timestamp ?? time.GetUtcNow().ToUnixTimeSeconds();
            var tripIds = feed.Entities
                .SelectMany(e => new[] { e.TripUpdate?.Trip?.TripId, e.Vehicle?.Trip?.TripId })
                .OfType<string>().Distinct().ToList();
            var lookup = LoadLookup(conn, tx, tripIds);
            var ctx = new ParseContext(conn, tx, raw, lookup, nowEpoch);

            int entities = 0, skipped = 0, corrupt = 0;
            string? firstCorrupt = null;
            foreach (var entity in feed.Entities)
            {
                tx.Save("ent");
                try
                {
                    var (p, s) = ParseEntity(ctx, entity);
                    entities += p;
                    skipped += s;
                    tx.Release("ent");
                }
                catch (Exception e) when (e is PostgresException or InvalidCastException or ArgumentException)
                {
                    tx.Rollback("ent");
                    corrupt++;
                    firstCorrupt ??= (entity.EntityId ?? "?") + " - " + e.Message;
                }
            }

            var note = corrupt > 0 ? $"{corrupt} entitas serult (kihagyva). elso serult entitas: {firstCorrupt}" : null;
            conn.Execute(
                "update kfg_rt_raw set parse_status = 'OK', parsed_at = @now, entities_count = @entities, skipped_count = @skipped, error_msg = @note where raw_id = @rawId",
                new { now = time.GetUtcNow(), entities, skipped, note = Cut(note, 4000), rawId },
                tx);
            tx.Commit();
        }
        catch (Exception e) when (e is ProtobufException or NpgsqlException or InvalidOperationException)
        {
            conn.Execute(
                "update kfg_rt_raw set parse_status = 'ERROR', parsed_at = @now, error_msg = @msg where raw_id = @rawId and parse_status = 'NEW'",
                new { now = time.GetUtcNow(), msg = Cut("Parse hiba: " + e.Message, 4000), rawId });
        }
    }

    private static Lookup LoadLookup(NpgsqlConnection conn, NpgsqlTransaction tx, List<string> tripIds)
    {
        var chosen = conn.Query<string>("select route_id from kfg_chosen_route where route_id is not null", transaction: tx).ToHashSet();
        var staticLoaded = conn.ExecuteScalar<bool>("select exists(select 1 from kfg_st_trip)", transaction: tx);
        var tripRoute = new Dictionary<string, string>();
        if (staticLoaded)
        {
            foreach (var chunk in tripIds.Chunk(500))
            {
                foreach (var (tid, rid) in conn.Query<(string, string)>(
                             "select trip_id, route_id from kfg_st_trip where trip_id = any(@ids)", new { ids = chunk }, tx))
                {
                    tripRoute[tid] = rid;
                }
            }
        }

        return new Lookup(staticLoaded, chosen, tripRoute);
    }

    private static bool KeepEntity(string? tripId, Lookup l)
    {
        if (!l.StaticLoaded || tripId is null)
        {
            return true;
        }

        // an unknown (extra) trip is kept on purpose
        return !l.TripRoute.TryGetValue(tripId, out var routeId) || l.Chosen.Contains(routeId);
    }

    private static string? RouteOf(string? tripId, Lookup l) =>
        tripId is not null && l.TripRoute.TryGetValue(tripId, out var r) ? r : null;

    private static (int Parsed, int Skipped) ParseEntity(ParseContext c, FeedEntity entity)
    {
        int parsed = 0, skipped = 0;
        if (entity.TripUpdate is { } tu)
        {
            var (p, s) = ParseTripUpdate(c, entity, tu);
            parsed += p;
            skipped += s;
        }

        if (entity.Vehicle is { } vp)
        {
            var (p, s) = ParseVehicle(c, entity, vp);
            parsed += p;
            skipped += s;
        }

        if (entity.Alert is { } alert)
        {
            ParseAlert(c, entity, alert);
            parsed++;
        }

        return (parsed, skipped);
    }

    private static (int, int) ParseTripUpdate(ParseContext c, FeedEntity entity, TripUpdate tu)
    {
        var trip = tu.Trip;
        var tripId = trip?.TripId;
        if (tripId is null || !KeepEntity(tripId, c.Lookup))
        {
            return (0, 1);
        }

        c.Conn.Execute(
            """
            insert into kfg_rt_trip_update (raw_id, entity_id, trip_id, route_id, direction_id, trip_start_date, trip_start_time,
              trip_schedule_rel, vehicle_id, vehicle_label, tu_timestamp, tu_delay, observed_at)
            values (@RawId, @EntityId, @TripId, @RouteId, @DirectionId, @StartDate, @StartTime, @Rel, @VehicleId, @VehicleLabel, @Ts, @Delay, @ObservedAt)
            on conflict do nothing
            """,
            new
            {
                c.Raw.RawId,
                entity.EntityId,
                TripId = tripId,
                RouteId = trip!.RouteId ?? RouteOf(tripId, c.Lookup),
                DirectionId = ToInt(trip.DirectionId),
                trip.StartDate,
                trip.StartTime,
                Rel = ToInt(trip.ScheduleRelationship),
                VehicleId = tu.Vehicle?.Id,
                VehicleLabel = tu.Vehicle?.Label,
                Ts = tu.Timestamp,
                Delay = ToInt(tu.Delay),
                ObservedAt = c.Raw.FetchedAt,
            },
            c.Tx);

        var rows = new List<StopTimeUpdate>();
        var skipped = 0;
        foreach (var stu in tu.StopTimeUpdates)
        {
            var ev = stu.Departure?.Time ?? stu.Arrival?.Time;
            if (ev is null || ev < c.NowEpoch - StuWindowBefore || ev > c.NowEpoch + StuWindowAfter)
            {
                skipped++;
                continue;
            }

            rows.Add(stu);
        }

        foreach (var chunk in rows.Chunk(200))
        {
            c.Conn.Execute(
                """
                insert into kfg_rt_stop_time_update (raw_id, trip_id, stop_sequence, stop_id, arrival_delay, arrival_time, arrival_uncertainty,
                  departure_delay, departure_time, departure_uncertainty, schedule_relationship, sched_arrival_time, sched_departure_time, observed_at)
                select @rawId, @tripId, u.seq, u.stop, u.ad, u.at, u.au, u.dd, u.dt, u.du, u.rel, u.sa, u.sd, @observedAt
                from unnest(@seq::int[], @stop::varchar[], @ad::int[], @at::bigint[], @au::int[], @dd::int[], @dt::bigint[], @du::int[],
                            @rel::int[], @sa::bigint[], @sd::bigint[]) as u(seq, stop, ad, at, au, dd, dt, du, rel, sa, sd)
                on conflict do nothing
                """,
                new
                {
                    rawId = c.Raw.RawId,
                    tripId,
                    observedAt = c.Raw.FetchedAt,
                    seq = chunk.Select(s => ToInt(s.StopSequence)).ToArray(),
                    stop = chunk.Select(s => s.StopId).ToArray(),
                    ad = chunk.Select(s => ToInt(s.Arrival?.Delay)).ToArray(),
                    at = chunk.Select(s => s.Arrival?.Time).ToArray(),
                    au = chunk.Select(s => ToInt(s.Arrival?.Uncertainty)).ToArray(),
                    dd = chunk.Select(s => ToInt(s.Departure?.Delay)).ToArray(),
                    dt = chunk.Select(s => s.Departure?.Time).ToArray(),
                    du = chunk.Select(s => ToInt(s.Departure?.Uncertainty)).ToArray(),
                    rel = chunk.Select(s => ToInt(s.ScheduleRelationship)).ToArray(),
                    sa = chunk.Select(s => s.SchedArrivalTime).ToArray(),
                    sd = chunk.Select(s => s.SchedDepartureTime).ToArray(),
                },
                c.Tx);
        }

        return (1, skipped);
    }

    private static (int, int) ParseVehicle(ParseContext c, FeedEntity entity, VehiclePosition vp)
    {
        var vehicleId = (vp.Vehicle?.Id ?? vp.Vehicle?.Label ?? "").Trim();
        if (vehicleId.Length == 0 || !c.SeenVehicles.Add(vehicleId))
        {
            return (0, 1);
        }

        var trip = vp.Trip;
        var tripId = trip?.TripId;
        if (!KeepEntity(tripId, c.Lookup))
        {
            return (0, 1);
        }

        c.Conn.Execute(
            """
            insert into kfg_rt_vehicle_position (raw_id, entity_id, trip_id, route_id, direction_id, trip_start_date, trip_schedule_rel,
              vehicle_id, vehicle_label, latitude, longitude, bearing, speed, current_stop_sequence, stop_id, current_status, vp_timestamp,
              congestion_level, occupancy_status, observed_at)
            values (@RawId, @EntityId, @TripId, @RouteId, @DirectionId, @StartDate, @Rel, @VehicleId, @VehicleLabel, @Lat, @Lon, @Bearing,
              @Speed, @Seq, @StopId, @Status, @Ts, @Congestion, @Occupancy, @ObservedAt)
            on conflict do nothing
            """,
            new
            {
                c.Raw.RawId,
                entity.EntityId,
                TripId = tripId,
                RouteId = trip?.RouteId ?? RouteOf(tripId, c.Lookup),
                DirectionId = ToInt(trip?.DirectionId),
                StartDate = trip?.StartDate,
                Rel = ToInt(trip?.ScheduleRelationship),
                VehicleId = vehicleId.Length > 64 ? vehicleId[..64] : vehicleId,
                VehicleLabel = vp.Vehicle?.Label,
                Lat = Dec(vp.Position?.Latitude),
                Lon = Dec(vp.Position?.Longitude),
                Bearing = Dec(vp.Position?.Bearing),
                Speed = Dec(vp.Position?.Speed),
                Seq = ToInt(vp.CurrentStopSequence),
                vp.StopId,
                Status = ToInt(vp.CurrentStatus),
                Ts = vp.Timestamp,
                Congestion = ToInt(vp.CongestionLevel),
                Occupancy = ToInt(vp.OccupancyStatus),
                ObservedAt = c.Raw.FetchedAt,
            },
            c.Tx);
        return (1, 0);
    }

    private static void ParseAlert(ParseContext c, FeedEntity entity, Alert alert)
    {
        var alertRowId = c.Conn.ExecuteScalar<long>(
            """
            insert into kfg_rt_alert (raw_id, alert_id, cause, effect, header_text, description_text, observed_at)
            values (@RawId, @AlertId, @Cause, @Effect, @Header, @Description, @ObservedAt) returning alert_row_id
            """,
            new
            {
                c.Raw.RawId,
                AlertId = entity.EntityId,
                Cause = ToInt(alert.Cause),
                Effect = ToInt(alert.Effect),
                Header = Cut(alert.HeaderText, 4000),
                Description = Cut(alert.DescriptionText, 4000),
                ObservedAt = c.Raw.FetchedAt,
            },
            c.Tx);

        foreach (var ie in alert.InformedEntities)
        {
            c.Tx.Save("ie");
            try
            {
                c.Conn.Execute(
                    """
                    insert into kfg_rt_alert_entity (raw_id, alert_row_id, agency_id, route_id, route_type, trip_id, stop_id, affects_chosen)
                    values (@RawId, @AlertRowId, @AgencyId, @RouteId, @RouteType, @TripId, @StopId, @AffectsChosen)
                    """,
                    new
                    {
                        c.Raw.RawId,
                        AlertRowId = alertRowId,
                        ie.AgencyId,
                        ie.RouteId,
                        RouteType = ToInt(ie.RouteType),
                        ie.TripId,
                        ie.StopId,
                        AffectsChosen = ie.RouteId is not null && c.Lookup.Chosen.Contains(ie.RouteId),
                    },
                    c.Tx);
                c.Tx.Release("ie");
            }
            catch (PostgresException)
            {
                // a broken informed entity is skipped, as in the Laravel version
                c.Tx.Rollback("ie");
            }
        }
    }

    private static int? ToInt(long? v) => v is null ? null : unchecked((int)v.Value);

    private static decimal? Dec(double? v) =>
        v is null || double.IsNaN(v.Value) || double.IsInfinity(v.Value) ? null : Math.Round((decimal)v.Value, 6);

    private static string? Cut(string? s, int max) => s is null ? null : (s.Length > max ? s[..max] : s);

    private sealed record RawRow(long RawId, string FeedType, string ParseStatus, DateTime FetchedAt, byte[]? Payload)
    {
        public RawRow() : this(0, "", "", default, null)
        {
        }
    }

    private sealed record Lookup(bool StaticLoaded, HashSet<string> Chosen, Dictionary<string, string> TripRoute);

    private sealed class ParseContext(NpgsqlConnection conn, NpgsqlTransaction tx, RawRow raw, Lookup lookup, long nowEpoch)
    {
        public NpgsqlConnection Conn { get; } = conn;
        public NpgsqlTransaction Tx { get; } = tx;
        public RawRow Raw { get; } = raw;
        public Lookup Lookup { get; } = lookup;
        public long NowEpoch { get; } = nowEpoch;
        public HashSet<string> SeenVehicles { get; } = [];
    }
}
