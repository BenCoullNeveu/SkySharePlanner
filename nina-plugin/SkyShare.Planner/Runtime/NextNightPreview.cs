using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NINA.Profile.Interfaces;
using SkyShare.Planner.Core;

namespace SkyShare.Planner.Runtime {

    /// <summary>
    /// At the end of a night (Session Complete): a brief preview of the next night.
    /// First looks for that night's plan in the plans folder; without one, assumes the
    /// Target Scheduler session runs (the fallback) and previews TS for that night.
    /// Posts a short summary and the chart to Discord ("next_night_preview"); saves
    /// nothing next to the plans, so Load Plan's own preview is unaffected.
    /// A preview only: never throws.
    /// </summary>
    public static class NextNightPreview {

        /// <summary>The night after the one now ending (sessions end after dawn, or early if aborted).</summary>
        public static DateOnly NextNight(DateTime now, int rolloverHour) => PlanLocator.NightOf(now, rolloverHour).AddDays(1);

        /// <returns>One line for the instruction's result text.</returns>
        public static async Task<string> Publish(IProfileService profile, SkyShareOptions o) {
            var night = NextNight(DateTime.Now, o.RolloverHour);
            var key = PlanLocator.NightKey(night);
            try {
                var astro = profile.ActiveProfile.AstrometrySettings;
                var site = new Site(astro.Latitude, astro.Longitude);

                string? path = null;
                try {
                    path = PlanLocator.Find(o.PlansDirectory, night);
                } catch (PlanException e) when (e.Message.StartsWith("No plan")) {
                    // no plan yet: Target Scheduler is the fallback
                } catch (PlanException e) {
                    StatusReporter.Warn("next_night_plan_problem", $"next night ({key}): {e.Message}");
                    return $"next night {key}: {e.Message}";
                }

                return path is null
                    ? await SchedulerFallback(profile, night, site)
                    : await FromPlan(path, night, site, o, profile);
            } catch (Exception e) {
                var inner = e is System.Reflection.TargetInvocationException { InnerException: { } ie } ? ie : e;
                NINA.Core.Utility.Logger.Error($"[SkyShare] next-night preview failed: {inner}");
                StatusReporter.Warn("next_night_preview_failed", $"could not preview next night ({key}): {inner.Message}");
                return $"next night {key}: preview failed ({inner.Message})";
            }
        }

        private static async Task<string> FromPlan(string path, DateOnly night, Site site, SkyShareOptions o, IProfileService profile) {
            NightPlan plan;
            try {
                plan = PlanParser.ParseFile(path);
            } catch (PlanException e) {
                var msg = $"next night's plan {Path.GetFileName(path)} can't be read: {e.Message}";
                StatusReporter.Warn("next_night_plan_invalid", msg);
                return msg;
            }
            var file = $"{night:yyyy-MM-dd}_next-night.png";
            string markdown, summary;
            byte[]? png = null;
            if (plan.Targets.Count == 0) {
                var est = await Task.Run(() => DarksEstimator.Estimate(plan, site, o.EstimateSettings));
                markdown = NextNightSummary.Darks(plan, est);
                summary = $"next night {night:yyyy-MM-dd}: calibration, {est.FrameCount} dark frame(s)";
                png = await Chart(() => NightChart.RenderDarksPng(plan, est, site));
            } else {
                var est = await Task.Run(() => NightEstimator.Estimate(plan, site, o.EstimateSettings));
                var fillEst = FillEstimator.Estimate(plan, est, site, o.EstimateSettings);
                var ts = fillEst is null ? null : await FillPreview.WithScheduler(fillEst, profile);
                markdown = NextNightSummary.Plan(plan, est, ts?.Fill);
                var imaged = est.Targets.Count(t => !t.Skipped);
                summary = $"next night {night:yyyy-MM-dd}: SkyShare plan, {imaged}/{est.Targets.Count} target(s), " +
                          $"{NightSummary.Hours(est.Targets.Sum(t => t.IntegrationSeconds))} of exposures";
                png = await Chart(() => NightChart.RenderPng(plan, est, site, o.MinAltitude, fill: ts?.Fill, settings: o.EstimateSettings));
                Post(summary, markdown, png, file, new { night = night.ToString("yyyy-MM-dd"), source = "plan", plan = Path.GetFileName(path) });
                if (ts != null) await FillPreview.Publish(plan, est, ts, site, imageBase: null, "next_night_fill_preview");
                return summary;
            }
            Post(summary, markdown, png, file, new { night = night.ToString("yyyy-MM-dd"), source = "plan", plan = Path.GetFileName(path) });
            return summary;
        }

        private static async Task<string> SchedulerFallback(IProfileService profile, DateOnly night, Site site) {
            var window = NightEstimator.Twilight(night, site);
            if (!TargetSchedulerBridge.IsInstalled) {
                var none = $"next night {night:yyyy-MM-dd}: no SkyShare plan yet, and Target Scheduler is not installed";
                StatusReporter.Report("next_night_preview", none, new { night = night.ToString("yyyy-MM-dd"), source = "none" });
                return none;
            }
            // From that evening's sunset: TS waits for its own twilight and target rules.
            var preview = await Task.Run(() => TargetSchedulerBridge.Preview(profile, window.Sunset));
            var markdown = NextNightSummary.Scheduler(preview, window);
            var blocks = SchedulerSummary.Blocks(preview.Frames);
            var scheduled = SchedulerSummary.Scheduled(preview, blocks);
            var summary = blocks.Count == 0
                ? $"next night {night:yyyy-MM-dd}: no SkyShare plan yet; Target Scheduler would image nothing"
                : $"next night {night:yyyy-MM-dd}: no SkyShare plan yet; Target Scheduler fallback, {scheduled.Count} target(s), " +
                  $"{NightSummary.Hours(blocks.Sum(b => b.IntegrationSeconds))} of exposures";
            byte[]? png = blocks.Count > 0 ? await Chart(() => NightChart.RenderPng(SchedulerSummary.Chart(preview, window, site), site)) : null;
            Post(summary, markdown, png, $"{night:yyyy-MM-dd}_next-night.png",
                 new { night = night.ToString("yyyy-MM-dd"), source = "target_scheduler", targets = scheduled.Count });
            return summary;
        }

        private static async Task<byte[]?> Chart(Func<byte[]> render) {
            try {
                return await Task.Run(render);
            } catch (Exception e) {
                StatusReporter.Warn("night_chart_failed", $"could not draw the next-night chart: {e.Message}", postToDiscord: false);
                return null;
            }
        }

        private static void Post(string summary, string markdown, byte[]? png, string file, object data) {
            var files = new List<StatusReporter.Attachment>();
            if (png != null) files.Add(new StatusReporter.Attachment(png, file));
            StatusReporter.ReportWithImages("next_night_preview", summary, markdown, files, data);
        }
    }
}
