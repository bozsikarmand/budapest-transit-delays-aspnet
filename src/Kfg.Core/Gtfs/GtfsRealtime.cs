namespace Kfg.Core.Gtfs;

public sealed record FeedHeader(string? Version, long? Incrementality, long? Timestamp);

public sealed record TripDescriptor(string? TripId, string? StartTime, string? StartDate, long? ScheduleRelationship, string? RouteId, long? DirectionId);

public sealed record VehicleDescriptor(string? Id, string? Label, string? LicensePlate);

/// <summary>Field 4 is read as speed (officially odometer is 4 and speed 5), matching the PL/SQL and Laravel versions.</summary>
public sealed record Position(double? Latitude, double? Longitude, double? Bearing, double? Speed);

public sealed record StopTimeEvent(long? Delay, long? Time, long? Uncertainty);

public sealed record StopTimeUpdate(
    long? StopSequence, StopTimeEvent? Arrival, StopTimeEvent? Departure, string? StopId, long? ScheduleRelationship,
    long? SchedArrivalTime, long? SchedDepartureTime);

public sealed record TripUpdate(TripDescriptor? Trip, VehicleDescriptor? Vehicle, long? Timestamp, long? Delay, IReadOnlyList<StopTimeUpdate> StopTimeUpdates);

public sealed record VehiclePosition(
    TripDescriptor? Trip, Position? Position, long? CurrentStopSequence, long CurrentStatus, long? Timestamp,
    long? CongestionLevel, string? StopId, VehicleDescriptor? Vehicle, long? OccupancyStatus);

public sealed record TimeRange(long? Start, long? End);

public sealed record EntitySelector(string? AgencyId, string? RouteId, long? RouteType, string? TripId, string? StopId);

public sealed record Alert(
    IReadOnlyList<TimeRange> ActivePeriods, IReadOnlyList<EntitySelector> InformedEntities, long? Cause, long? Effect,
    string? HeaderText, string? DescriptionText);

public sealed record FeedEntity(string? EntityId, long IsDeleted, TripUpdate? TripUpdate, VehiclePosition? Vehicle, Alert? Alert);

public sealed record FeedMessage(FeedHeader Header, IReadOnlyList<FeedEntity> Entities);
