namespace Kfg.Core.Gtfs;

/// <summary>Rebuilds kfg_agg_scheduled after a new static GTFS load (implemented by MetricsBuilder).</summary>
public interface IScheduledAggregateBuilder
{
    void BuildScheduled();
}
