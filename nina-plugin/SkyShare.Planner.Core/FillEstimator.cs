using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SkyShare.Planner.Core {

    /// <summary>
    /// The plan's fill, simulated after the targets for the night preview.
    /// Start is when SkyShare Targets hands over to SkyShare Fill (the night estimate's
    /// Handover: after the last target, imaged or skipped, on a clear sky).
    ///   darks / bias     - FramesStart = Start + park/cover time; Darks is the rounds' timeline;
    ///                      End = the last frame.
    ///   target_scheduler - End = dawn (TS stops by its own rules; its own preview, run from
    ///                      Start, says what it images).
    /// Skipped (with the reason) when no time is left.
    /// </summary>
    public sealed record FillEstimate(
        FillSettings Fill, DateTime Start, DateTime? FramesStart, DateTime End,
        DarksEstimate? Darks, string? SkippedReason) {
        public string Mode => Fill.Mode;
        public bool Skipped => SkippedReason != null;
        public bool IsTargetScheduler => Mode == FillPlanner.TargetScheduler;

        /// <summary>Target Scheduler: what TS's own preview (run from Start) says, e.g. "3 target(s), 2h40 of exposures".</summary>
        public string? Detail { get; init; }

        /// <summary>"darks", "bias" or "Target Scheduler".</summary>
        public string Name => IsTargetScheduler ? "Target Scheduler" : Mode;
    }

    public static class FillEstimator {

        /// <summary>The fill after `est`; null when the plan has no fill.</summary>
        public static FillEstimate? Estimate(NightPlan plan, NightEstimate est, Site site, EstimateSettings s,
                                             TimeZoneInfo? zone = null) {
            zone ??= TimeZoneInfo.Local;
            var f = plan.Fill;
            if (f.Mode == FillPlanner.None || !FillPlanner.Modes.Contains(f.Mode)) return null;
            var start = est.Handover;
            var window = new NightWindow(est.Night, est.Sunset, est.Dusk, est.Dawn, est.Sunrise, est.DarknessLabel);

            if (f.Mode == FillPlanner.TargetScheduler) {
                return start >= est.Dawn
                    ? new FillEstimate(f, start, null, start, null, $"no dark time left after the targets ({start:HH:mm}, dawn {est.Dawn:HH:mm})")
                    : new FillEstimate(f, start, start, est.Dawn, null, null);
            }

            // darks / bias: SkyShare Fill skips them when `until` has already passed.
            var until = DarksEstimator.UntilTime(est.Night, site, f.Until, zone);
            if (start >= until)
                return new FillEstimate(f, start, null, start, null,
                    $"{DarkPlanner.UntilLabel(f.Until)} ({until:HH:mm}) has passed when the targets finish at {start:HH:mm}");
            var framesStart = start.AddSeconds(s.ParkCoverSeconds);
            var darks = DarksEstimator.Simulate(FillPlanner.AsDarks(f), window, framesStart, site, s, zone,
                                                bias: f.Mode == FillPlanner.Bias);
            return new FillEstimate(f, start, framesStart, darks.Finish, darks, null);
        }

        /// <summary>One line for the chart legend.</summary>
        public static string Describe(FillEstimate e) {
            if (e.Skipped) return $"skipped: {e.SkippedReason}";
            if (e.IsTargetScheduler)
                return e.Detail is null
                    ? $"{e.Start:HH:mm} → dawn {e.End:HH:mm} · {NightSummary.Hours((e.End - e.Start).TotalSeconds)} · no client · TS picks its targets from here"
                    : $"{e.Start:HH:mm} → {e.End:HH:mm} · {e.Detail} · no client";
            var d = e.Darks!;
            return $"{e.FramesStart:HH:mm}–{e.End:HH:mm} · {d.FrameCount} {(e.Mode == FillPlanner.Bias ? "bias" : "dark")} frame(s) in {d.Rounds} round(s) · " +
                   $"until {d.UntilText} · parks + closes the panel at {e.Start:HH:mm}";
        }

        /// <summary>Markdown for the fill's own Discord post (with the darks timeline chart).</summary>
        public static string Caption(FillEstimate e) {
            var lines = new List<string>();
            if (e.Skipped) {
                lines.Add($"**Fill ({e.Name})**: WARNING: skipped, {e.SkippedReason}.");
                return string.Join("\n", lines);
            }
            if (e.IsTargetScheduler) {
                lines.Add($"**Fill: Target Scheduler** from ~{e.Start:HH:mm} (after the targets) until TS stops, ~dawn {e.End:HH:mm}. No client.");
                return string.Join("\n", lines);
            }
            var d = e.Darks!;
            lines.Add($"**Fill: {e.Mode}** after the targets, estimate: **{d.FrameCount} frames**" +
                      (e.Mode == FillPlanner.Darks ? $", {NightSummary.Hours(d.Seconds)} of exposures" : "") +
                      $", {e.FramesStart:HH:mm} → ~{e.End:HH:mm} · {d.Rounds} round(s) until {d.UntilText}");
            for (int i = 0; i < d.Sets.Count; i++) {
                var x = d.Sets[i];
                lines.Add($"{i + 1}. {x.Label()} → {x.Frames} frame(s)" +
                          (e.Mode == FillPlanner.Darks ? $", {NightSummary.Hours(x.Seconds)}" : ""));
            }
            lines.AddRange(d.Notes.Select(n => $"Warning: {n}"));
            lines.Add($"-# Starts when the targets finish (~{e.Start:HH:mm}, clear sky), " +
                      $"then {(e.FramesStart!.Value - e.Start).TotalMinutes.ToString("0", CultureInfo.InvariantCulture)} min to stop guiding, park and close the panel.");
            return string.Join("\n", lines);
        }
    }
}
