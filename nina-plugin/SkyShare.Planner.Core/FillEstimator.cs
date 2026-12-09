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
    ///                      Start, says what it images). Also fills the Gaps: the waits before
    ///                      targets (their "start", or rising above the minimum altitude).
    /// Skipped (with the reason) when no time is left after the targets (Target Scheduler: less
    /// than MinFillMinutes before dawn; the mount parks instead); that is about the part after
    /// the targets only - the gaps still run.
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

        /// <summary>Target Scheduler only: fill windows before targets (waits), in time order.</summary>
        public IReadOnlyList<FillGap> Gaps { get; init; } = Array.Empty<FillGap>();

        /// <summary>Anything to run at all: the part after the targets, or a gap.</summary>
        public bool Runs => !Skipped || Gaps.Count > 0;

        /// <summary>Every window TS runs in: the gaps, then the part after the targets.</summary>
        public IReadOnlyList<(DateTime Start, DateTime End)> Windows =>
            Gaps.Select(g => (g.Start, g.End))
                .Concat(Skipped || !IsTargetScheduler ? Enumerable.Empty<(DateTime, DateTime)>() : new[] { (Start, End) })
                .ToList();
    }

    /// <summary>
    /// A Target Scheduler fill window while the sequence waits for a target: from when the
    /// sequence reaches it to its ready time minus the buffer (TS has stopped by then).
    /// </summary>
    public sealed record FillGap(int TargetIndex, string BeforeTarget, DateTime Start, DateTime End) {
        public override string ToString() => $"{Start:HH:mm}–{End:HH:mm} before {BeforeTarget}";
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
                var gaps = Gaps(est, s);
                var reason = AfterTargetsTooShort(start, est.Dawn, s);
                return (reason != null
                    ? new FillEstimate(f, start, null, start, null, reason)
                    : new FillEstimate(f, start, start, est.Dawn, null, null)) with { Gaps = gaps };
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

        /// <summary>
        /// The waits before targets long enough for a Target Scheduler fill: from when the
        /// sequence reaches the target to its ready time minus GapBufferMinutes, if that
        /// leaves at least MinFillMinutes. Only Target Scheduler fills gaps; darks and bias
        /// only run after the targets (no mid-night park / panel cycles).
        /// </summary>
        public static IReadOnlyList<FillGap> Gaps(NightEstimate est, EstimateSettings s) {
            var gaps = new List<FillGap>();
            for (int i = 0; i < est.Targets.Count; i++) {
                var t = est.Targets[i];
                if (t.ReachedAt is not { } from || t.ArriveTime is not { } ready) continue;
                var end = Window(from, ready, s);
                if (end is { } e) gaps.Add(new FillGap(i, t.Name, from, e));
            }
            return gaps;
        }

        /// <summary>
        /// Why a Target Scheduler fill after the targets (from `start` to dawn) doesn't run:
        /// less than MinFillMinutes left. Null when it runs.
        /// </summary>
        public static string? AfterTargetsTooShort(DateTime start, DateTime dawn, EstimateSettings s) {
            if (start >= dawn) return $"no dark time left after the targets ({start:HH:mm}, dawn {dawn:HH:mm}); the mount parks";
            var left = (dawn - start).TotalMinutes;
            return left < s.MinFillMinutes
                ? $"only {left:0} min left after the targets ({start:HH:mm} to dawn {dawn:HH:mm}), less than the {s.MinFillMinutes:0} min minimum; the mount parks"
                : null;
        }

        /// <summary>
        /// The waits with nothing running, when the mount parks: waits before targets that aren't
        /// filled and are longer than GapBufferMinutes (a shorter wait just holds position), and,
        /// when nothing runs after the targets (no fill, or it is skipped), from the last target to dawn.
        /// TargetIndex is -1 for the part after the targets.
        /// </summary>
        public static IReadOnlyList<FillGap> Parked(NightEstimate est, FillEstimate? fill, EstimateSettings s) {
            var parked = new List<FillGap>();
            for (int i = 0; i < est.Targets.Count; i++) {
                var t = est.Targets[i];
                if (t.ReachedAt is not { } from || t.ArriveTime is not { } ready) continue;
                if (fill?.Gaps.Any(g => g.TargetIndex == i) == true) continue;
                if (ParksFor(from, ready, s)) parked.Add(new FillGap(i, t.Name, from, ready));
            }
            if ((fill is null || fill.Skipped) && est.Handover < est.Dawn)
                parked.Add(new FillGap(-1, "dawn", est.Handover, est.Dawn));
            return parked;
        }

        /// <summary>A wait with no fill from `from` to `ready` parks the mount when it is longer than the buffer.</summary>
        public static bool ParksFor(DateTime from, DateTime ready, EstimateSettings s) =>
            (ready - from).TotalMinutes > Math.Max(s.GapBufferMinutes, 5);

        /// <summary>The fill window's end for a wait from `from` to `ready`; null when it's shorter than MinFillMinutes.</summary>
        public static DateTime? Window(DateTime from, DateTime ready, EstimateSettings s) {
            var end = ready.AddMinutes(-s.GapBufferMinutes);
            return (end - from).TotalMinutes >= s.MinFillMinutes ? end : null;
        }

        private static string GapText(FillEstimate e) =>
            e.Gaps.Count == 0 ? "" : string.Join(", ", e.Gaps.Select(g => $"{g.Start:HH:mm}–{g.End:HH:mm}"));

        /// <summary>One line for the chart legend.</summary>
        public static string Describe(FillEstimate e) {
            if (e.IsTargetScheduler && e.Gaps.Count > 0) {
                var windows = GapText(e) + (e.Skipped ? "" : $", {e.Start:HH:mm} → {e.End:HH:mm}");
                var hours = NightSummary.Hours(e.Windows.Sum(w => (w.End - w.Start).TotalSeconds));
                return $"{windows} · " + (e.Detail ?? $"{hours} while no client target runs") + " · no client";
            }
            if (e.Skipped) return e.IsTargetScheduler ? $"not run: {e.SkippedReason}" : $"skipped: {e.SkippedReason}";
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
            if (e.IsTargetScheduler && e.Gaps.Count > 0) {
                lines.Add($"**Fill: Target Scheduler** whenever no client target runs: {GapText(e)}" +
                          (e.Skipped ? "" : $", then ~{e.Start:HH:mm} until TS stops, ~dawn {e.End:HH:mm}") +
                          ". No client.");
                return string.Join("\n", lines);
            }
            if (e.Skipped) {
                lines.Add(e.IsTargetScheduler ? $"**Fill ({e.Name})**: not run, {e.SkippedReason}."
                                              : $"**Fill ({e.Name})**: WARNING: skipped, {e.SkippedReason}.");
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
