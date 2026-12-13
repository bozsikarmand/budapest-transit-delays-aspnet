using Dapper;
using Kfg.Core.Data;

namespace Kfg.Core.Feeds;

public static class FeedTypes
{
    public const string TripUpdates = "TRIP_UPDATES";
    public const string VehiclePositions = "VEHICLE_POSITIONS";
    public const string Alerts = "ALERTS";
    public const string GtfsZip = "GTFS_ZIP";
    public const string Weather = "WEATHER";
}

/// <summary>Writes rows into kfg_rt_raw (payload as binary bytea, error text cut to 4000 characters).</summary>
public sealed class RawLog(KfgDb db, TimeProvider time)
{
    public void Insert(string feedType, int? httpStatus, long? feedTs, byte[]? payload, string parseStatus, string? error = null)
    {
        using var conn = db.Open();
        conn.Execute(
            """
            insert into kfg_rt_raw (feed_type, fetched_at, http_status, feed_timestamp, payload, payload_bytes, error_msg, parse_status)
            values (@feedType, @fetchedAt, @httpStatus, @feedTs, @payload, @bytes, @error, @parseStatus)
            """,
            new
            {
                feedType,
                fetchedAt = time.GetUtcNow(),
                httpStatus,
                feedTs,
                payload,
                bytes = payload?.Length,
                error = error is null ? null : (error.Length > 4000 ? error[..4000] : error),
                parseStatus,
            });
    }
}
