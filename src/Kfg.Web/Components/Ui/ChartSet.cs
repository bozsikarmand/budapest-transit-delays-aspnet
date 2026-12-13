namespace Kfg.Web.Components.Ui;

/// <summary>One Chart.js dataset.</summary>
public sealed record ChartSet(string Label, IReadOnlyList<object?> Data);
