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
    ///   target_scheduler - Target Scheduler's own plan preview, run from the time the
    ///                      SkyShare targets finish (not from now or dusk), so it shows what
    ///                      TS would really image in the time that is left.
    /// A preview only: never throws.
    /// </summary>
    public static class FillPreview {

        /// <summary>TS's preview from the fill's start; null when TS isn't installed or the preview fails.</summary>
        public sealed record TsFill(FillEstimate Fill, TsPreview? Preview, IReadOnlyList<TsBlock> Blocks);

        /// <summary>
        /// For a Target Scheduler fill: runs TS's preview from fill.Start and returns the fill with
        /// End = TS's last frame (so the altitude chart's bar ends where TS does). Other fills: as is.
        /// </summary>
        public static async Task<TsFill> WithScheduler(FillEstimate fill, IProfileService profile) {
            if (!fill.IsTargetScheduler || fill.Skipped) return new TsFill(fill, null, Array.Empty<TsBlock>());
            if (!TargetSchedulerBridge.IsInstalled)
                return new TsFill(fill with { Detail = "Target Scheduler not installed" }, null, Array.Empty<TsBlock>());
            try {
                var preview = await Task.Run(() => TargetSchedulerBridge.Preview(profile, fill.Start));
                var blocks = SchedulerSummary.Blocks(preview.Frames.Where(f => f.Start >= fill.Start));
                if (blocks.Count == 0)
                    return new TsFill(fill with { End = fill.Start, Detail = "TS would image nothing in the time left" }, preview, blocks);
                var scheduled = SchedulerSummary.Scheduled(preview, blocks);
                var detail = $"TS: {scheduled.Count} target(s), {NightSummary.Hours(blocks.Sum(b => b.IntegrationSeconds))} of exposures";
                return new TsFill(fill with { End = blocks[^1].End, Detail = detail }, preview, blocks);
            } catch (Exception e) {
                var inner = e is System.Reflection.TargetInvocationException { InnerException: { } ie } ? ie : e;
                NINA.Core.Utility.Logger.Error($"[SkyShare] fill scheduler preview failed: {inner}");
                return new TsFill(fill with { Detail = $"TS preview failed: {inner.Message}" }, null, Array.Empty<TsBlock>());
            }
        }

        /// <param name="imageBase">Save the chart as imageBase + ".fill.png" (next to the plan); null = don't save.</param>
        public static async Task Publish(NightPlan plan, NightEstimate est, TsFill ts, Site site, string? imageBase, string eventName) {
            var fill = ts.Fill;
            try {
                var night = $"{est.Night:yyyy-MM-dd}";
                if (fill.Skipped) {
                    StatusReporter.Warn("fill_not_reached", $"{night}: fill ({fill.Name}) {fill.SkippedReason} (clear-sky estimate)");
                    return;
                }
                byte[]? png = null;
                string markdown, summary;
                if (fill.IsTargetScheduler) {
                    var window = new NightWindow(est.Night, est.Sunset, est.Dusk, est.Dawn, est.Sunrise, est.DarknessLabel);
                    var head = $"**Fill: Target Scheduler** from ~{fill.Start:HH:mm}, when the SkyShare targets finish (clear-sky estimate). No client. " +
                               "TS's own plan preview from that time:";
                    if (ts.Preview is null) {
                        markdown = $"{head}\nWARNING: no preview: {fill.Detail}";
                        summary = $"fill: Target Scheduler from ~{fill.Start:HH:mm} ({fill.Detail})";
                    } else {
                        markdown = head + "\n" + SchedulerSummary.Markdown(ts.Preview, window, site);
                        summary = ts.Blocks.Count == 0
                            ? $"fill: Target Scheduler from ~{fill.Start:HH:mm} would image nothing"
                            : $"fill: Target Scheduler from ~{fill.Start:HH:mm}, {fill.Detail}, until ~{fill.End:HH:mm}";
                        if (ts.Blocks.Count > 0) {
                            var model = SchedulerSummary.Chart(ts.Preview, window, site) with {
                                Title = $"Fill {night}: Target Scheduler after the targets" +
                                        (string.IsNullOrWhiteSpace(ts.Preview.Profile) ? "" : $" — {ts.Preview.Profile}"),
                                Marker = (fill.Start, $"SkyShare targets done, TS from {fill.Start:HH:mm}"),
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
                    markdown,
                });
            } catch (Exception e) {
                StatusReporter.Warn("fill_preview_failed", $"could not preview the fill: {e.Message}");
            }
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
