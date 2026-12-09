using System;
using System.Collections.Generic;
using System.Linq;

namespace SkyShare.Planner.Core {

    /// <summary>A stretch of time a target is being imaged.</summary>
    public sealed record ChartSegment(DateTime Start, DateTime End);

    /// <summary>
    /// One target on the altitude chart: its curve (dotted), the stretches it is
    /// imaged (solid), and its legend line. ProgressBefore/After (0..100), when set,
    /// draw a completion bar in the legend: done before tonight, and what tonight adds.
    /// </summary>
    public sealed record ChartSeries(
        string Name, double RaHours, double DecDeg,
        IReadOnlyList<ChartSegment> Imaging,
        string Legend, bool Warn = false,
        double? ProgressBefore = null, double? ProgressAfter = null);

    /// <summary>
    /// The plan's fill on the altitude chart: a flat bar after the targets (it has no altitude
    /// curve). Thin from Start to FramesStart (parking / closing the panel), thick from
    /// FramesStart to End. Skipped = legend line only.
    /// </summary>
    public sealed record ChartFill(string Name, DateTime Start, DateTime? FramesStart, DateTime End,
                                   string Legend, bool Skipped) {
        /// <summary>More fill bars before targets (a Target Scheduler fill in the waits); drawn even when Skipped.</summary>
        public IReadOnlyList<ChartSegment> Gaps { get; init; } = Array.Empty<ChartSegment>();
    }

    /// <summary>Everything the night chart draws. MinAltitude null = no limit line.</summary>
    public sealed record ChartModel(
        string Title, string Subtitle, NightWindow Window, double? MinAltitude,
        IReadOnlyList<ChartSeries> Series, DateTime? Finish, ChartFill? Fill = null) {
        /// <summary>An extra labelled vertical line, e.g. where a Target Scheduler fill takes over.</summary>
        public (DateTime Time, string Label)? Marker { get; init; }

        /// <summary>Stretches to dim (e.g. the SkyShare client targets on a Target Scheduler fill chart); replaces the Marker's dimming.</summary>
        public IReadOnlyList<ChartSegment>? Dimmed { get; init; }

        /// <summary>When the mount parks with nothing to run (FillEstimator.Parked): drawn as a low dotted bar.</summary>
        public IReadOnlyList<ChartSegment> Parked { get; init; } = Array.Empty<ChartSegment>();
    }

    public static class ChartModels {

        /// <summary>The SkyShare plan preview: one series per plan target, in plan order.</summary>
        /// <param name="settings">Given: the parked waits are drawn too.</param>
        public static ChartModel FromEstimate(NightPlan plan, NightEstimate est, double minAltitude, FillEstimate? fill = null,
                                              EstimateSettings? settings = null) {
            var series = new List<ChartSeries>();
            for (int i = 0; i < plan.Targets.Count; i++) {
                var t = plan.Targets[i];
                var e = est.Targets[i];
                Sexagesimal.TryParseRaHours(t.Ra, out var ra);
                Sexagesimal.TryParseDecDegrees(t.Dec, out var dec);
                var imaging = !e.Skipped && e.ImagingStart is { } s && e.End is { } f
                    ? new[] { new ChartSegment(s, f) } : Array.Empty<ChartSegment>();
                series.Add(new ChartSeries(e.Name, ra, dec, imaging, NightSummary.Describe(e), e.Skipped));
            }
            var title = $"Night plan {est.Night:yyyy-MM-dd}" + (string.IsNullOrWhiteSpace(plan.Client) ? "" : $" — {plan.Client}");
            var window = new NightWindow(est.Night, est.Sunset, est.Dusk, est.Dawn, est.Sunrise, est.DarknessLabel);
            var chartFill = fill is null ? null
                : new ChartFill($"Fill: {fill.Name}", fill.Start, fill.FramesStart, fill.End, FillEstimator.Describe(fill), !fill.Runs) {
                    Gaps = fill.Gaps.Select(g => new ChartSegment(g.Start, g.End)).ToList(),
                };
            return new ChartModel(title, "clear-sky estimate · solid = imaging · dotted = not scheduled" +
                                         (fill is { Runs: true } ? " · flat bar = fill" : ""),
                                  window, minAltitude, series, est.Finish, chartFill) {
                Parked = settings is null ? Array.Empty<ChartSegment>()
                    : FillEstimator.Parked(est, fill, settings).Select(g => new ChartSegment(g.Start, g.End)).ToList(),
            };
        }
    }
}
