namespace Kfg.Core.Time;

/// <summary>
/// Calendar helpers. Stored times are UTC; nap (day) and ora (hour) follow
/// the Europe/Budapest calendar.
/// </summary>
public sealed class BudapestClock(TimeProvider time)
{
    public static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Budapest");

    public DateTimeOffset UtcNow => time.GetUtcNow();

    public DateTimeOffset LocalNow => TimeZoneInfo.ConvertTime(UtcNow, Zone);

    public DateOnly Today => DateOnly.FromDateTime(LocalNow.DateTime);

    public int CurrentHour => LocalNow.Hour;

    public static DateTimeOffset ToLocal(DateTimeOffset utc) => TimeZoneInfo.ConvertTime(utc, Zone);

    public static DateOnly LocalDate(DateTimeOffset utc) => DateOnly.FromDateTime(ToLocal(utc).DateTime);

    public static int LocalHour(DateTimeOffset utc) => ToLocal(utc).Hour;

    /// <summary>Budapest midnight of the given day, as a UTC instant.</summary>
    public static DateTimeOffset MidnightUtc(DateOnly day)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, Zone.GetUtcOffset(local)).ToUniversalTime();
    }

    /// <summary>
    /// Start of the GTFS service day: noon minus 12 hours. It differs from midnight on the two clock-change days.
    /// </summary>
    public static DateTimeOffset ServiceDayStartUtc(DateOnly day)
    {
        var noon = day.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Unspecified);
        return new DateTimeOffset(noon, Zone.GetUtcOffset(noon)).ToUniversalTime().AddHours(-12);
    }

    /// <summary>[Budapest 00:00 of day, next Budapest 00:00) in UTC.</summary>
    public static (DateTimeOffset From, DateTimeOffset To) DayWindowUtc(DateOnly day) =>
        (MidnightUtc(day), MidnightUtc(day.AddDays(1)));
}
