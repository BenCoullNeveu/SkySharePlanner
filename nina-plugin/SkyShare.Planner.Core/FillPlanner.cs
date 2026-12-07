using System.Collections.Generic;
using System.Linq;

namespace SkyShare.Planner.Core {

    /// <summary>
    /// The plan's "fill" section: what runs in the SkyShare Fill container once the targets
    /// are done. No NINA references, so it's unit tested.
    ///   none             - nothing (default)
    ///   darks / bias     - rounds of the fill sets until `until`, with the scope parked and covered
    ///   target_scheduler - the Target Scheduler container placed inside SkyShare Fill.
    ///                      Its frames never belong to a client: they get no SkyStack job.
    /// </summary>
    public static class FillPlanner {
        public const string None = "none";
        public const string Darks = "darks";
        public const string Bias = "bias";
        public const string TargetScheduler = "target_scheduler";

        public static readonly IReadOnlyList<string> Modes = new[] { None, Darks, Bias, TargetScheduler };

        /// <summary>darks or bias: the fill takes calibration frames itself.</summary>
        public static bool TakesFrames(FillSettings f) => f.Mode is Darks or Bias;

        /// <summary>NINA image type for the fill frames.</summary>
        public static string ImageType(FillSettings f) => f.Mode == Bias ? "BIAS" : "DARK";

        /// <summary>
        /// The fill frames as a darks session for DarksBuilder: every set repeats in rounds
        /// until `until`. Bias frames use exposure 0, i.e. the camera's shortest.
        /// </summary>
        public static DarkSettings AsDarks(FillSettings f) => new() {
            Order = DarkPlanner.FixedFirst,
            Until = f.Until,
            Sets = f.Sets.Select(s => new DarkSet {
                Exposure = f.Mode == Bias ? 0 : s.Exposure,
                Count = s.Count, Gain = s.Gain, Offset = s.Offset, Binning = s.Binning, Repeat = true,
            }).ToList(),
        };

        /// <summary>One fill set as text: "300s g100 ×2" (darks) or "g0 ×20" (bias).</summary>
        public static string Label(FillSettings f, DarkSet s) {
            var settings = (s.Gain >= 0 ? $" g{s.Gain}" : "") + (s.Offset >= 0 ? $" o{s.Offset}" : "") +
                           (s.Binning > 1 ? $" bin{s.Binning}" : "");
            return f.Mode == Bias ? $"{settings.TrimStart()} ×{s.Count}".TrimStart()
                                  : $"{s.Exposure:0.###}s{settings} ×{s.Count}";
        }

        /// <summary>Short text for the Load Plan summary and logs.</summary>
        public static string Describe(FillSettings f) => f.Mode switch {
            Darks or Bias => $"fill: rounds of {f.Mode} ({string.Join(", ", f.Sets.Select(s => Label(f, s)))}) " +
                             $"until {DarkPlanner.UntilLabel(f.Until)}",
            TargetScheduler => "fill: Target Scheduler after the targets (no client)",
            _ => "no fill",
        };

        /// <summary>Distinct clients of the plan's targets, in target order (no-client targets left out).</summary>
        public static IReadOnlyList<string> Clients(NightPlan plan) =>
            plan.Targets.Select(plan.ClientOf).OfType<string>()
                .Distinct(System.StringComparer.OrdinalIgnoreCase).ToList();
    }
}
