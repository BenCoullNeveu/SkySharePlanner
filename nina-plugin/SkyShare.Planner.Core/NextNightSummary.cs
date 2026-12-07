using System;
using System.Collections.Generic;
using System.Linq;

namespace SkyShare.Planner.Core {

    /// <summary>
    /// Short Discord text for the next-night preview that Session Complete posts at the
    /// end of a night: the next night's SkyShare plan if one is already in the plans
    /// folder, otherwise what Target Scheduler would run (the fallback).
    /// </summary>
    public static class NextNightSummary {
        private const string Footer = "-# Clear-sky estimate; tonight's Load Plan or Scheduler Preview posts the full preview.";

        /// <summary>Imaging plan: one line per target.</summary>
        public static string Plan(NightPlan plan, NightEstimate est, FillEstimate? fill = null) {
            var imaged = est.Targets.Where(t => !t.Skipped).ToList();
            var lines = new List<string> {
                $"**Next night {est.Night:yyyy-MM-dd}** · SkyShare plan" + (string.IsNullOrWhiteSpace(plan.Client) ? "" : $" for {plan.Client}"),
                $"{imaged.Count}/{est.Targets.Count} target(s), {NightSummary.Hours(est.Targets.Sum(t => t.IntegrationSeconds))} of exposures" +
                    (est.Finish is { } f ? $", done ~{f:HH:mm}" : "") + $" · dark {est.Dusk:HH:mm} → {est.Dawn:HH:mm}",
            };
            for (int i = 0; i < est.Targets.Count; i++) {
                var t = est.Targets[i];
                lines.Add(t.Skipped
                    ? $"{i + 1}. {t.Name}: WARNING: {t.Outcome}"
                    : $"{i + 1}. {t.Name} {t.ImagingStart:HH:mm}–{t.End:HH:mm}, {NightSummary.Hours(t.IntegrationSeconds)}");
            }
            if (imaged.Count == 0) lines.Add("WARNING: nothing would be imaged with this plan.");
            if (fill != null)
                lines.Add(fill.Skipped ? $"Fill ({fill.Name}): WARNING: skipped, {fill.SkippedReason}"
                                       : $"Fill: {fill.Name} {FillEstimator.Describe(fill)}");
            lines.Add(Footer);
            return Trim(lines);
        }

        /// <summary>Calibration plan: the darks in one line each.</summary>
        public static string Darks(NightPlan plan, DarksEstimate est) {
            var lines = new List<string> {
                $"**Next night {est.Window.Night:yyyy-MM-dd}** · calibration night" + (string.IsNullOrWhiteSpace(plan.Client) ? "" : $" ({plan.Client})"),
                $"{est.FrameCount} dark frame(s), {NightSummary.Hours(est.Seconds)} of exposures, {est.Start:HH:mm} → ~{est.Finish:HH:mm}",
            };
            lines.AddRange(est.Sets.Select((s, i) => $"{i + 1}. {s.Label()}: {s.Frames} frame(s)"));
            lines.AddRange(est.Notes.Select(n => $"WARNING: {n}"));
            lines.Add(Footer);
            return Trim(lines);
        }

        /// <summary>No plan yet: Target Scheduler's preview for that night.</summary>
        public static string Scheduler(TsPreview p, NightWindow window) {
            var blocks = SchedulerSummary.Blocks(p.Frames);
            var scheduled = SchedulerSummary.Scheduled(p, blocks);
            var lines = new List<string> {
                $"**Next night {window.Night:yyyy-MM-dd}** · no SkyShare plan yet, Target Scheduler fallback",
            };
            if (blocks.Count == 0) {
                lines.Add(p.Targets.Count == 0
                    ? "WARNING: no active Target Scheduler projects with exposures left."
                    : "WARNING: Target Scheduler would not image anything.");
            } else {
                lines.Add($"{scheduled.Count} target(s), {NightSummary.Hours(blocks.Sum(b => b.IntegrationSeconds))} of exposures, " +
                          $"{blocks[0].Start:HH:mm} → {blocks[^1].End:HH:mm} · dark {window.Dusk:HH:mm} → {window.Dawn:HH:mm}");
                foreach (var (t, i) in scheduled.Select((t, i) => (t, i))) {
                    var mine = blocks.Where(b => b.TargetKey == t.TargetKey).ToList();
                    lines.Add($"{i + 1}. {t.Name} ({t.Project}) {string.Join(", ", mine.Select(b => $"{b.Start:HH:mm}–{b.End:HH:mm}"))}, " +
                              $"{NightSummary.Hours(mine.Sum(b => b.IntegrationSeconds))} · {SchedulerSummary.Progress(t)}");
                }
            }
            lines.Add("-# TS plan preview (no overheads); a plan saved for that night replaces it.");
            return Trim(lines);
        }

        private static string Trim(List<string> lines) {
            var text = string.Join("\n", lines);
            return text.Length <= 1900 ? text : text[..1890] + "\n…";
        }
    }
}
