using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NINA.Profile.Interfaces;
using SkyShare.Planner.Core;

namespace SkyShare.Planner.Runtime {

    /// <summary>
    /// The fill's part of the night preview, after the altitude chart:
    ///   darks / bias     - the rounds' timeline chart (same look as a calibration night).
    ///   target_scheduler - Target Scheduler's own plan preview, run from the start of each
    ///                      fill window (the waits before targets, and when the SkyShare
    ///                      targets finish), keeping only the frames inside that window, so
    ///                      it shows what TS would really image in the time it gets.
    /// A preview only: never throws.
    /// </summary>
    public static class FillPreview {

        /// <summary>TS's preview from the fill's start; null when TS isn't installed or the preview fails.</summary>
        public sealed record TsFill(FillEstimate Fill, TsPreview? Preview, IReadOnlyList<TsBlock> Blocks);

        /// <summary>
        /// For a Target Scheduler fill: runs TS's preview from the start of each window and returns
        /// the fill with End = TS's last frame after the targets (so the altitude chart's bar ends
        /// where TS does), and the windows' frames merged into one preview. Other fills: as is.
        /// </summary>
        public static async Task<TsFill> WithScheduler(FillEstimate fill, IProfileService profile) {
            if (!fill.IsTargetScheduler || !fill.Runs) return new TsFill(fill, null, Array.Empty<TsBlock>());
            if (!TargetSchedulerBridge.IsInstalled)
                return new TsFill(fill with { Detail = "Target Scheduler not installed" }, null, Array.Empty<TsBlock>());
            try {
                var previews = new List<(TsPreview Preview, List<TsFrame> Kept)>();
                foreach (var (start, end) in fill.Windows) {
                    var p = await Task.Run(() => TargetSchedulerBridge.Preview(profile, start));
                    previews.Add((p, p.Frames.Where(f => f.Start >= start && f.End <= end.AddMinutes(1)).ToList()));
                }
                var preview = Merge(previews);
                var blocks = SchedulerSummary.Blocks(preview.Frames);
                var afterTargets = fill.Skipped ? new List<TsBlock>() : blocks.Where(b => b.Start >= fill.Start).ToList();
                if (!fill.Skipped) fill = fill with { End = afterTargets.Count > 0 ? afterTargets[^1].End : fill.Start };
                if (blocks.Count == 0)
                    return new TsFill(fill with { Detail = "TS would image nothing in the time it gets" }, preview, blocks);
                var scheduled = SchedulerSummary.Scheduled(preview, blocks);
                var detail = $"TS: {scheduled.Count} target(s), {NightSummary.Hours(blocks.Sum(b => b.IntegrationSeconds))} of exposures";
                return new TsFill(fill with { Detail = detail }, preview, blocks);
            } catch (Exception e) {
                var inner = e is System.Reflection.TargetInvocationException { InnerException: { } ie } ? ie : e;
                NINA.Core.Utility.Logger.Error($"[SkyShare] fill scheduler preview failed: {inner}");
                return new TsFill(fill with { Detail = $"TS preview failed: {inner.Message}" }, null, Array.Empty<TsBlock>());
            }
        }

        /// <summary>
        /// One preview from the per-window ones: the kept frames, and each target's "after"
        /// completion cut down to the share of its previewed frames that fit in the windows.
        /// </summary>
        private static TsPreview Merge(List<(TsPreview Preview, List<TsFrame> Kept)> previews) {
            var first = previews[0].Preview;
            var targets = first.Targets.Select(t => {
                var gain = 0.0;
                foreach (var (p, kept) in previews) {
                    var mine = p.Targets.FirstOrDefault(x => x.TargetKey == t.TargetKey);
                    if (mine is null) continue;
                    double all = p.Frames.Where(f => f.TargetKey == t.TargetKey).Sum(f => f.Exposure);
                    double kept1 = kept.Where(f => f.TargetKey == t.TargetKey).Sum(f => f.Exposure);
                    if (all > 0) gain += (mine.PercentAfter - mine.PercentBefore) * kept1 / all;
                }
                return t with { PercentAfter = Math.Min(100, t.PercentBefore + gain) };
            }).ToList();
            return new TsPreview(first.From, first.Profile, previews.SelectMany(x => x.Kept).OrderBy(f => f.Start).ToList(), targets);
        }

        /// <param name="imageBase">Save the chart as imageBase + ".fill.png" (next to the plan); null = don't save.</param>
        public static async Task Publish(NightPlan plan, NightEstimate est, TsFill ts, Site site, string? imageBase, string eventName) {
            var fill = ts.Fill;
            try {
                var night = $"{est.Night:yyyy-MM-dd}";
                if (fill.Skipped) {
                    StatusReporter.Warn("fill_not_reached", $"{night}: fill ({fill.Name}) {fill.SkippedReason} (clear-sky estimate)" +
                                        (fill.Runs ? "; it still runs in the gaps before targets" : ""));
                    if (!fill.Runs) return;
                }
                byte[]? png = null;
                string markdown, summary;
                if (fill.IsTargetScheduler) {
                    var window = new NightWindow(est.Night, est.Sunset, est.Dusk, est.Dawn, est.Sunrise, est.DarknessLabel);
                    var when = fill.Gaps.Count == 0
                        ? $"from ~{fill.Start:HH:mm}, when the SkyShare targets finish"
                        : "whenever no client target runs: " + string.Join(", ", fill.Windows.Select(w => $"{w.Start:HH:mm}–{w.End:HH:mm}"));
                    var head = $"**Fill: Target Scheduler** {when} (clear-sky estimate). No client. " +
                               "TS's own plan preview, run from the start of each window:";
                    var span = fill.Gaps.Count == 0 ? $"from ~{fill.Start:HH:mm}" : $"in {fill.Windows.Count} window(s) from ~{fill.Windows[0].Start:HH:mm}";
                    if (ts.Preview is null) {
                        markdown = $"{head}\nWARNING: no preview: {fill.Detail}";
                        summary = $"fill: Target Scheduler {span} ({fill.Detail})";
                    } else {
                        markdown = head + "\n" + SchedulerSummary.Markdown(ts.Preview, window, site);
                        summary = ts.Blocks.Count == 0
                            ? $"fill: Target Scheduler {span} would image nothing"
                            : $"fill: Target Scheduler {span}, {fill.Detail}, until ~{ts.Blocks[^1].End:HH:mm}";
                        if (ts.Blocks.Count > 0) {
                            var model = SchedulerSummary.Chart(ts.Preview, window, site) with {
                                Title = $"Fill {night}: Target Scheduler " + (fill.Gaps.Count == 0 ? "after the targets" : "around the targets") +
                                        (string.IsNullOrWhiteSpace(ts.Preview.Profile) ? "" : $" — {ts.Preview.Profile}"),
                                Marker = fill.Skipped ? null : (fill.Start, $"SkyShare targets done, TS from {fill.Start:HH:mm}"),
                                Dimmed = fill.Gaps.Count == 0 ? null : ClientTime(fill, window),
                            };
                            png = await Chart(() => NightChart.RenderPng(model, site));
                        }
                    }
                } else {
                    markdown = FillEstimator.Caption(fill);
                    var d = fill.Darks!;
                    summary = $"fill: {d.FrameCount} {(fill.Mode == FillPlanner.Bias ? "bias" : "dark")} frame(s), {fill.FramesStart:HH:mm} to ~{fill.End:HH:mm}";
                    png = await Chart(() => NightChart.RenderFillPng(plan, fill, site));
                    foreach (var n in d.Notes) StatusReporter.Warn("fill_estimate", n, postToDiscord: false);
                }

                string? imageName = null;
                var files = new List<StatusReporter.Attachment>();
                if (png != null) {
                    imageName = imageBase is null ? $"{night}_fill.png" : Path.GetFileName(imageBase) + ".fill.png";
                    if (imageBase != null) {
                        try { await File.WriteAllBytesAsync(imageBase + ".fill.png", png); }
                        catch (Exception e) { NINA.Core.Utility.Logger.Warning($"[SkyShare] could not save the fill chart: {e.Message}"); }
                    }
                    files.Add(new StatusReporter.Attachment(png, imageName));
                }
                if (markdown.Length > 1900) markdown = markdown[..1890] + "\n…";
                StatusReporter.ReportWithImages(eventName, summary, markdown, files, new {
                    image = imageBase is null ? null : imageName,
                    mode = fill.Mode, start = fill.Start, frames_start = fill.FramesStart, end = fill.End,
                    frames = fill.Darks?.FrameCount, rounds = fill.Darks?.Rounds, detail = fill.Detail,
                    gaps = fill.Gaps.Select(g => new { before = g.BeforeTarget, start = g.Start, end = g.End }),
                    markdown,
                });
            } catch (Exception e) {
                StatusReporter.Warn("fill_preview_failed", $"could not preview the fill: {e.Message}");
            }
        }

        /// <summary>The night outside the fill windows (the SkyShare targets' time), to dim on the TS chart.</summary>
        private static IReadOnlyList<ChartSegment> ClientTime(FillEstimate fill, NightWindow w) {
            var dim = new List<ChartSegment>();
            var t = w.Sunset.AddHours(-1);
            foreach (var (start, end) in fill.Windows) {
                if (start > t) dim.Add(new ChartSegment(t, start));
                if (end > t) t = end;
            }
            if (fill.Skipped) dim.Add(new ChartSegment(t, w.Sunrise.AddHours(1)));
            return dim;
        }

        private static async Task<byte[]?> Chart(Func<byte[]> render) {
            try {
                return await Task.Run(render);
            } catch (Exception e) {
                StatusReporter.Warn("night_chart_failed", $"could not draw the fill chart: {e.Message}", postToDiscord: false);
                return null;
            }
        }
    }
}
