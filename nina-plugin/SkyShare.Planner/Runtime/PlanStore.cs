using System;
using System.Collections.Generic;
using System.Linq;
using NINA.Sequencer.Conditions;
using NINA.Sequencer.Container;
using NINA.Sequencer.SequenceItem.FilterWheel;
using NINA.Sequencer.SequenceItem.FlatDevice;
using NINA.Sequencer.SequenceItem.Imaging;
using SkyShare.Planner.Core;

namespace SkyShare.Planner.Runtime {

    /// <summary>
    /// Shared state for one night, set by "SkyShare: Load Plan" and read by the
    /// Targets / Flats containers. One NINA instance runs one sequence at a time,
    /// so a process-wide store is sufficient.
    /// </summary>
    public static class PlanStore {
        private static readonly object Gate = new();
        private static readonly Dictionary<ISequenceContainer, int> TargetIndexByBlock = new();
        private static readonly Dictionary<int, double> MechanicalByIndex = new();
        private static readonly List<(TrainedFlatExposure item, FlatSpec spec, double rotation)> FlatItems = new();
        private static readonly List<string> FlatsSkipped = new();
        private static readonly List<(int index, TakeManyExposures item)> DarkItems = new();
        private static readonly List<(int index, TakeManyExposures item)> FillItems = new();
        // Saved light frames per target index, per filter (from NINA's ImageSaved event).
        private static readonly Dictionary<int, Dictionary<string, int>> LightsByTarget = new();
        private static readonly Dictionary<int, DateTime> ExposuresStartedAt = new();
        private static readonly HashSet<int> LimitReported = new();

        public static NightPlan? Plan { get; private set; }
        public static string? PlanPath { get; private set; }
        public static DateTime LoadedAt { get; private set; }

        /// <summary>A plan with no targets: SkyShareAstro Session runs the calibration sequence instead of its body.</summary>
        public static bool IsCalibrationNight => Plan is { Targets.Count: 0 };

        /// <summary>SkyShareAstro Session took over tonight's darks, so SkyShare Darks containers skip them.</summary>
        public static bool DarksInSession { get; set; }

        /// <summary>SkyShare Fill started tonight's fill (darks, bias or Target Scheduler).</summary>
        public static bool FillRan { get; set; }

        /// <summary>Site settings from "SkyShare: Load Plan", used when generating blocks.</summary>
        public static BuildOptions Options { get; private set; } = new();

        public static void Set(NightPlan plan, string path, BuildOptions options) {
            lock (Gate) {
                Plan = plan;
                PlanPath = path;
                Options = options;
                LoadedAt = DateTime.Now;
                DarksInSession = false;
                FillRan = false;
                FillItems.Clear();
                TargetIndexByBlock.Clear();
                MechanicalByIndex.Clear();
                FlatItems.Clear();
                FlatsSkipped.Clear();
                DarkItems.Clear();
                LightsByTarget.Clear();
                ExposuresStartedAt.Clear();
                LimitReported.Clear();
            }
        }

        // --- frames, timing and limits per target ---------------------------

        public static int? TargetIndex(string targetName) {
            var plan = Plan;
            if (plan is null) return null;
            var i = plan.Targets.FindIndex(t => string.Equals(t.Name, targetName, StringComparison.OrdinalIgnoreCase));
            return i < 0 ? null : i;
        }

        /// <summary>Called for every saved LIGHT frame. Frames are matched to plan targets by name (names are unique).</summary>
        public static void RecordLight(string targetName, string filter) {
            lock (Gate) {
                if (TargetIndex(targetName) is not { } i) return;
                if (!LightsByTarget.TryGetValue(i, out var byFilter)) LightsByTarget[i] = byFilter = new(StringComparer.OrdinalIgnoreCase);
                byFilter[filter] = byFilter.GetValueOrDefault(filter) + 1;
            }
        }

        public static int LightsSaved(int index) {
            lock (Gate) return LightsByTarget.TryGetValue(index, out var f) ? f.Values.Sum() : 0;
        }

        /// <summary>When this target's exposures began; the first call marks it.</summary>
        public static DateTime ExposuresStarted(int index) {
            lock (Gate) {
                if (!ExposuresStartedAt.TryGetValue(index, out var t)) ExposuresStartedAt[index] = t = DateTime.Now;
                return t;
            }
        }

        /// <summary>True the first time a limit stops this target, so it's reported once.</summary>
        public static bool FirstLimitReport(int index) {
            lock (Gate) return LimitReported.Add(index);
        }

        public static NightPlan Require() =>
            Plan ?? throw new PlanException("No plan loaded. Put 'SkyShare: Load Plan' at the start of the sequence.");

        // --- target blocks generated by SkyShareTargets ---------------------

        public static void RegisterTargetBlock(ISequenceContainer block, int index) {
            lock (Gate) TargetIndexByBlock[block] = index;
        }

        public static void ClearTargetBlocks() {
            lock (Gate) { TargetIndexByBlock.Clear(); MechanicalByIndex.Clear(); }
        }

        /// <summary>Walks up from any item to the generated target block it lives in.</summary>
        public static int? FindTargetIndex(NINA.Sequencer.SequenceItem.ISequenceItem item) {
            lock (Gate) {
                for (ISequenceContainer? p = item.Parent; p != null; p = p.Parent)
                    if (TargetIndexByBlock.TryGetValue(p, out var i)) return i;
            }
            return null;
        }

        public static void RecordMechanicalPosition(int index, double mechanical) {
            lock (Gate) MechanicalByIndex[index] = mechanical;
        }

        /// <summary>
        /// What happened to each target tonight. "Ran" = at least one light frame
        /// was taken, which is what flats care about.
        /// </summary>
        public static IReadOnlyDictionary<int, TargetRunRecord> RunRecords() {
            var counts = LightCounts();
            lock (Gate) {
                return TargetIndexByBlock.ToDictionary(
                    kv => kv.Value,
                    kv => new TargetRunRecord(
                        Ran: counts.TryGetValue(kv.Value, out var c) && c.Values.Sum() > 0,
                        MechanicalPosition: MechanicalByIndex.TryGetValue(kv.Value, out var m) ? m : null));
            }
        }

        /// <summary>
        /// Light frames per target per filter (for the session manifest and flats).
        /// Uses the saved-frame log; falls back to the Smart Exposure loop counters for
        /// a target with no logged frames. Those counters reset when a cycle repeats,
        /// so they undercount in cycle mode, but they still show whether a target ran.
        /// </summary>
        public static IReadOnlyDictionary<int, IReadOnlyDictionary<string, int>> LightCounts() {
            lock (Gate) {
                return TargetIndexByBlock.ToDictionary(
                    kv => kv.Value,
                    kv => LightsByTarget.TryGetValue(kv.Value, out var logged) && logged.Count > 0
                        ? (IReadOnlyDictionary<string, int>)new Dictionary<string, int>(logged, StringComparer.OrdinalIgnoreCase)
                        : SequenceTree.Descendants<SmartExposure>(kv.Key)
                            .Select(se => (
                                filter: se.Items.OfType<SwitchFilter>().FirstOrDefault()?.Filter?.Name ?? "?",
                                done: se.Conditions.OfType<LoopCondition>().Sum(lc => lc.CompletedIterations)))
                            .GroupBy(x => x.filter, StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(g => g.Key, g => g.Sum(x => x.done), StringComparer.OrdinalIgnoreCase));
            }
        }

        // --- darks generated by SkyShareDarks -------------------------------

        public static void SetDarks(IEnumerable<(int index, TakeManyExposures item)> items) {
            lock (Gate) { DarkItems.Clear(); DarkItems.AddRange(items); }
        }

        /// <summary>
        /// Frames per plan dark set, in plan order. Uses Take Exposure's ExposureCount,
        /// which (unlike the loop counter) isn't reset when a repeat round starts again.
        /// </summary>
        public static IReadOnlyList<DarkSetResult> DarkResults() {
            var plan = Plan;
            if (plan is null) return Array.Empty<DarkSetResult>();
            lock (Gate) {
                return plan.Darks.Sets.Select((set, i) => new DarkSetResult(set,
                    DarkItems.Where(d => d.index == i)
                        .Sum(d => d.item.Items.OfType<TakeExposure>().Sum(t => t.ExposureCount)))).ToList();
            }
        }

        // --- fill frames generated by SkyShareFill --------------------------

        public static void SetFill(IEnumerable<(int index, TakeManyExposures item)> items) {
            lock (Gate) { FillItems.Clear(); FillItems.AddRange(items); }
        }

        /// <summary>Whether the fill started, and frames per darks/bias fill set (Take Exposure counters, like DarkResults).</summary>
        public static FillResult FillResults() {
            var plan = Plan;
            if (plan is null) return new FillResult(false, Array.Empty<DarkSetResult>());
            lock (Gate) {
                var sets = !FillPlanner.TakesFrames(plan.Fill) ? new List<DarkSetResult>()
                    : FillPlanner.AsDarks(plan.Fill).Sets.Select((set, i) => new DarkSetResult(set,
                        FillItems.Where(d => d.index == i)
                            .Sum(d => d.item.Items.OfType<TakeExposure>().Sum(t => t.ExposureCount)))).ToList();
                return new FillResult(FillRan, sets);
            }
        }

        // --- flats generated by SkyShareFlats -------------------------------

        public static void SetFlats(IEnumerable<(TrainedFlatExposure item, FlatSpec spec, double rotation)> items,
                                    IEnumerable<string> skipped) {
            lock (Gate) {
                FlatItems.Clear(); FlatItems.AddRange(items);
                FlatsSkipped.Clear(); FlatsSkipped.AddRange(skipped);
            }
        }

        public static (IReadOnlyList<FlatSetResult> sets, IReadOnlyList<string> skipped) FlatResults() {
            lock (Gate) {
                var sets = FlatItems.Select(f => new FlatSetResult(
                    f.spec, f.rotation,
                    // Trained Flat Exposure keeps its loop on an inner container
                    SequenceTree.Descendants<ISequenceContainer>(f.item).Prepend(f.item)
                        .SelectMany(c => SequenceTree.Conditions(c).OfType<LoopCondition>())
                        .Sum(lc => lc.CompletedIterations))).ToList();
                return (sets, FlatsSkipped.ToList());
            }
        }
    }
}
