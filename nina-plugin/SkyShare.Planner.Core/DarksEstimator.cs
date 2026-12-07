using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SkyShare.Planner.Core {

    /// <summary>One dark set on the timeline: frames taken and when it is exposing.</summary>
    public sealed class DarkSetEstimate {
        public DarkSetEstimate(DarkSet set) => Set = set;
        public DarkSet Set { get; }
        public int Frames { get; internal set; }
        /// <summary>Stretches this set is exposing (back-to-back frames merged).</summary>
        public List<ChartSegment> Blocks { get; } = new();
        public double Seconds => Frames * Set.Exposure;

        /// <summary>"300s x20 · gain 100 · fixed"</summary>
        /// <summary>A bias set (fill mode bias): no exposure time to show.</summary>
        public bool Bias { get; init; }

        public string Label() {
            var s = Set;
            var bits = new List<string> { (Bias ? $"bias x{s.Count}" : $"{s.Exposure:0.##}s x{s.Count}") + (s.Repeat ? " per round" : "") };
            bits.Add(s.Gain == -1 ? "camera gain" : $"gain {s.Gain}");
            if (s.Offset != -1) bits.Add($"offset {s.Offset}");
            if (s.Binning != 1) bits.Add($"bin {s.Binning}");
            bits.Add(s.Repeat ? "repeating" : "fixed");
            return string.Join(" · ", bits);
        }
    }

    /// <summary>A calibration night's darks, simulated. All times are observatory clock times.</summary>
    public sealed record DarksEstimate(
        NightWindow Window, DateTime Start, DateTime Until, string UntilLabel, string Order,
        IReadOnlyList<DarkSetEstimate> Sets, DateTime Finish, int Rounds, IReadOnlyList<string> Notes) {
        public bool HasRepeat => Sets.Any(s => s.Set.Repeat);
        public int FrameCount => Sets.Sum(s => s.Frames);
        public double Seconds => Sets.Sum(s => s.Seconds);

        /// <summary>"astronomical dawn (05:41)", or just "05:30" for a clock time.</summary>
        public string UntilText {
            get {
                var t = Until.ToString("HH:mm", CultureInfo.InvariantCulture);
                return UntilLabel == t ? t : $"{UntilLabel} ({t})";
            }
        }
    }

    /// <summary>
    /// Clear-sky timeline of a calibration night, for the night preview. Follows the
    /// DarkPlanner / DarksBuilder rules (and the bot's night_chart.py, keep them in step):
    ///   fixed sets: `count` frames each, run once, no time check
    ///   repeating sets: rounds of `count` frames from each, `until` checked between frames
    ///   order fixed_first (default) or repeat_first; the rounds are skipped if `until` has passed.
    /// Starts at dusk, or now if the night is under way. Per frame: exposure + frame overhead.
    /// Cooling and cover time are not included.
    /// </summary>
    public static class DarksEstimator {
        private static readonly Dictionary<string, double> UntilAltitudes = new() {
            [DarkPlanner.AstronomicalDawn] = -18, [DarkPlanner.NauticalDawn] = -12,
            [DarkPlanner.CivilDawn] = -6, [DarkPlanner.Sunrise] = -0.833,
        };

        /// <summary>Clock time the repeating rounds stop at: a dawn event or "HH:MM".</summary>
        public static DateTime UntilTime(DateOnly night, Site site, string until, TimeZoneInfo? zone = null) {
            zone ??= TimeZoneInfo.Local;
            if (!UntilAltitudes.TryGetValue(until, out var alt)) return NightEstimator.ClockInNight(night, until);
            return NightEstimator.Crossing(site, zone, night.ToDateTime(new TimeOnly(12, 0)), alt) is { } c
                ? c.Up
                : NightEstimator.Twilight(night, site, zone).Sunrise; // the sun never gets that low
        }

        public static DarksEstimate Estimate(NightPlan plan, Site site, EstimateSettings s,
                                             TimeZoneInfo? zone = null, DateTime? notBefore = null) {
            zone ??= TimeZoneInfo.Local;
            var night = DateOnly.ParseExact(plan.Night, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var w = NightEstimator.Twilight(night, site, zone);
            var start = w.Dusk;
            if (notBefore is { } nb && nb > w.Dusk && nb < w.Dawn) start = nb;
            return Simulate(plan.Darks, w, start, site, s, zone);
        }

        /// <summary>
        /// The darks from `start` (a calibration night's dusk, or a fill's start after the
        /// targets). `bias`: label the sets as bias frames.
        /// </summary>
        public static DarksEstimate Simulate(DarkSettings d, NightWindow w, DateTime start, Site site, EstimateSettings s,
                                             TimeZoneInfo? zone = null, bool bias = false) {
            zone ??= TimeZoneInfo.Local;
            var notes = new List<string>();
            var until = UntilTime(w.Night, site, d.Until, zone);
            var untilName = DarkPlanner.UntilLabel(d.Until);
            var sets = d.Sets.Select(x => new DarkSetEstimate(x) { Bias = bias }).ToList();
            var t = start;
            var rounds = 0;

            void Frame(DarkSetEstimate e) {
                var end = t.AddSeconds(e.Set.Exposure);
                if (e.Blocks.Count > 0 && (t - e.Blocks[^1].End).TotalSeconds <= s.FrameOverheadSeconds + 1)
                    e.Blocks[^1] = e.Blocks[^1] with { End = end };
                else
                    e.Blocks.Add(new ChartSegment(t, end));
                e.Frames++;
                t = end.AddSeconds(s.FrameOverheadSeconds);
            }

            void FixedPhase() {
                foreach (var e in sets.Where(e => !e.Set.Repeat))
                    for (int k = 0; k < e.Set.Count; k++) Frame(e);
            }

            void RepeatPhase() {
                var rep = sets.Where(e => e.Set.Repeat).ToList();
                if (rep.Count == 0 || rep.All(e => e.Set.Count <= 0)) return;
                if (t >= until) {
                    var hhmm = until.ToString("HH:mm", CultureInfo.InvariantCulture);
                    notes.Add($"the repeating sets are skipped: {untilName}" + (untilName == hhmm ? "" : $" ({hhmm})") +
                              $" has passed when their turn comes at {t:HH:mm}");
                    return;
                }
                while (t < until) {
                    foreach (var e in rep)
                        for (int k = 0; k < e.Set.Count; k++) {
                            if (t >= until) return;
                            Frame(e);
                        }
                    rounds++;
                }
            }

            if (d.Order == DarkPlanner.RepeatFirst) { RepeatPhase(); FixedPhase(); }
            else { FixedPhase(); RepeatPhase(); }
            if (t > w.Sunrise)
                notes.Add($"the darks run past sunrise ({w.Sunrise:HH:mm}) until ~{t:HH:mm}; the camera must stay covered");
            return new DarksEstimate(w, start, until, untilName, d.Order, sets, t, rounds, notes);
        }

        /// <summary>Discord text to go with the darks chart.</summary>
        public static string Caption(DarksEstimate est) {
            var lines = new List<string> {
                $"Darks timeline, estimate: **{est.FrameCount} frames**, {NightSummary.Hours(est.Seconds)} of exposures, " +
                $"{est.Start:HH:mm} → ~{est.Finish:HH:mm}" +
                (est.HasRepeat ? $" · {est.Rounds} round(s) of the repeating sets until {est.UntilText}" : ""),
            };
            for (int i = 0; i < est.Sets.Count; i++) {
                var e = est.Sets[i];
                lines.Add($"{i + 1}. {e.Label()} → {e.Frames} frame(s), {NightSummary.Hours(e.Seconds)}");
            }
            lines.AddRange(est.Notes.Select(n => $"Warning: {n}"));
            lines.Add("Assumes the darks start at dusk (or now, if later); cooling and cover time not included.");
            return string.Join("\n", lines);
        }
    }
}
