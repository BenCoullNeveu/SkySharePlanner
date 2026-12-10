using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NINA.Core.Utility;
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
        // From the first to the last light frame, per target (max_hours, and saved for a restart).
        private static readonly Dictionary<int, double> OnTargetSeconds = new();

        // ---- restored after a mid-night restart (see SessionProgress) ----------
        private static readonly Dictionary<int, double> RestoredMechanical = new();
        private static readonly Dictionary<int, int> RestoredLights = new();
        private static readonly Dictionary<int, double> RestoredSeconds = new();
        private static int[] DarkCarried = Array.Empty<int>(), FillCarried = Array.Empty<int>();
        private static int resumed;
        private static bool savePending;

        public static NightPlan? Plan { get; private set; }
        public static string? PlanPath { get; private set; }
        public static DateTime LoadedAt { get; private set; }

        /// <summary>A plan with no targets: SkyShareAstro Session runs the calibration sequence instead of its body.</summary>
        public static bool IsCalibrationNight => Plan is { Targets.Count: 0 };

        /// <summary>SkyShareAstro Session took over tonight's darks, so SkyShare Darks containers skip them.</summary>
        public static bool DarksInSession { get; set; }

        private static bool fillRan;
        /// <summary>SkyShare Fill started tonight's fill (darks, bias or Target Scheduler).</summary>
        public static bool FillRan { get => fillRan; set { fillRan = value; if (value) SaveSoon(); } }

        /// <summary>Site settings from "SkyShare: Load Plan", used when generating blocks.</summary>
        public static BuildOptions Options { get; private set; } = new();

        /// <summary>Stores tonight's plan. Returns what was restored from a saved progress file, or null.</summary>
        public static SessionProgress? Set(NightPlan plan, string path, BuildOptions options) {
            lock (Gate) {
                Plan = plan;
                PlanPath = path;
                Options = options;
                LoadedAt = DateTime.Now;
                DarksInSession = false;
                fillRan = false;
                FillItems.Clear();
                TargetIndexByBlock.Clear();
                MechanicalByIndex.Clear();
                FlatItems.Clear();
                FlatsSkipped.Clear();
                DarkItems.Clear();
                LightsByTarget.Clear();
                ExposuresStartedAt.Clear();
                LimitReported.Clear();
                OnTargetSeconds.Clear();
                return Restore(plan, path);
            }
        }

        // --- saved progress (restart recovery) ------------------------------

        /// <summary>Reads "&lt;plan&gt;.progress.json" if it was saved for this plan and night. Call under Gate.</summary>
        private static SessionProgress? Restore(NightPlan plan, string path) {
            RestoredMechanical.Clear(); RestoredLights.Clear(); RestoredSeconds.Clear();
            DarkCarried = Array.Empty<int>(); FillCarried = Array.Empty<int>();
            resumed = 0;
            SessionProgress? saved = null;
            try {
                var file = ProgressPath(path);
                if (File.Exists(file)) saved = SessionProgress.Parse(File.ReadAllText(file));
            } catch (Exception e) {
                Logger.Warning($"[SkyShare] could not read saved progress: {e.Message}");
            }
            if (saved is null || !saved.Matches(Path.GetFileName(path), plan.Night) || saved.IsEmpty) return null;

            foreach (var (name, t) in saved.Targets) {
                if (TargetIndex(name) is not { } i) continue; // the plan no longer has this target
                if (t.LightsTotal > 0) {
                    LightsByTarget[i] = new Dictionary<string, int>(t.Lights, StringComparer.OrdinalIgnoreCase);
                    RestoredLights[i] = t.LightsTotal;
                }
                if (t.Mechanical is { } m) RestoredMechanical[i] = m;
                if (t.SecondsOnTarget > 0) RestoredSeconds[i] = OnTargetSeconds[i] = t.SecondsOnTarget;
                if (t.LimitReached) LimitReported.Add(i);
            }
            DarkCarried = saved.DarkFrames.ToArray();
            FillCarried = saved.FillFrames.ToArray();
            fillRan = saved.FillRan;
            resumed = saved.Resumed + 1;
            saved.Resumed = resumed;
            return saved;
        }

        public static string ProgressPath(string planPath) =>
            Path.Combine(Path.GetDirectoryName(planPath) ?? "", SessionProgress.FileName(Path.GetFileName(planPath)));

        /// <summary>Tonight's progress as it would be saved now.</summary>
        public static SessionProgress? Snapshot() {
            var plan = Plan; var path = PlanPath;
            if (plan is null || path is null) return null;
            var runs = RunRecords();
            var darks = DarkResults();
            var fill = FillResults();
            lock (Gate) {
                var p = new SessionProgress {
                    Plan = Path.GetFileName(path), Night = plan.Night, SavedUtc = DateTime.UtcNow, Resumed = resumed,
                    DarkFrames = darks.Select(d => d.FramesTaken).ToList(),
                    FillFrames = fill.Sets.Select(d => d.FramesTaken).ToList(),
                    FillRan = fill.Ran,
                };
                for (var i = 0; i < plan.Targets.Count; i++) {
                    var lights = LightsByTarget.TryGetValue(i, out var l) ? l : null;
                    var mech = runs.TryGetValue(i, out var r) ? r.MechanicalPosition : null;
                    if ((lights is null || lights.Count == 0) && mech is null && !LimitReported.Contains(i)) continue;
                    p.Targets[plan.Targets[i].Name] = new TargetProgress {
                        Lights = lights is null ? new(StringComparer.OrdinalIgnoreCase) : new(lights, StringComparer.OrdinalIgnoreCase),
                        Mechanical = mech,
                        SecondsOnTarget = OnTargetSeconds.GetValueOrDefault(i),
                        LimitReached = LimitReported.Contains(i),
                    };
                }
                return p;
            }
        }

        /// <summary>Saves within a few seconds; several calls in a row make one write.</summary>
        public static void SaveSoon() {
            lock (Gate) {
                if (savePending || Plan is null) return;
                savePending = true;
            }
            _ = Task.Run(async () => {
                await Task.Delay(TimeSpan.FromSeconds(5));
                lock (Gate) savePending = false;
                SaveNow();
            });
        }

        /// <summary>Writes "&lt;plan&gt;.progress.json" (atomically). Never throws.</summary>
        public static void SaveNow() {
            try {
                var path = PlanPath;
                if (path is null || Snapshot() is not { } p || p.IsEmpty) return;
                var file = ProgressPath(path);
                var tmp = Path.Combine(Path.GetDirectoryName(file) ?? "", "." + Path.GetFileName(file) + ".tmp");
                lock (SaveGate) {
                    File.WriteAllText(tmp, p.ToJson());
                    File.Move(tmp, file, overwrite: true);
                }
            } catch (Exception e) {
                Logger.Warning($"[SkyShare] could not save tonight's progress: {e.Message}");
            }
        }
        private static readonly object SaveGate = new();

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
                OnTargetSeconds[i] = (DateTime.Now - ExposuresStarted(i)).TotalSeconds;
            }
            SaveSoon();
        }

        public static int LightsSaved(int index) {
            lock (Gate) return LightsByTarget.TryGetValue(index, out var f) ? f.Values.Sum() : 0;
        }

        /// <summary>
        /// When this target's exposures began; the first call marks it. After a restart the
        /// time already spent on the target before it counts too (max_hours).
        /// </summary>
        public static DateTime ExposuresStarted(int index) {
            lock (Gate) {
                if (!ExposuresStartedAt.TryGetValue(index, out var t))
                    ExposuresStartedAt[index] = t = DateTime.Now - TimeSpan.FromSeconds(RestoredSeconds.GetValueOrDefault(index));
                return t;
            }
        }

        /// <summary>True the first time a limit stops this target, so it's reported once.</summary>
        public static bool FirstLimitReport(int index) {
            bool first;
            lock (Gate) first = LimitReported.Add(index);
            if (first) SaveSoon();
            return first;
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
            SaveSoon();
        }

        /// <summary>
        /// The rotator angle for a target's flats. After a restart a target can have an
        /// angle from before and one from after (re-centered): use the one most of its
        /// lights were taken at. Call under Gate.
        /// </summary>
        private static double? Mechanical(int index) {
            var now = MechanicalByIndex.TryGetValue(index, out var n) ? n : (double?)null;
            if (!RestoredMechanical.TryGetValue(index, out var before)) return now;
            if (now is null) return before;
            var lightsBefore = RestoredLights.GetValueOrDefault(index);
            var lightsAfter = (LightsByTarget.TryGetValue(index, out var l) ? l.Values.Sum() : 0) - lightsBefore;
            return lightsBefore >= lightsAfter ? before : now;
        }

        /// <summary>Targets tonight: those with a generated block, plus any restored with frames from before a restart.</summary>
        private static IEnumerable<int> TargetIndices() =>
            TargetIndexByBlock.Values.Concat(RestoredLights.Keys).Concat(RestoredMechanical.Keys).Distinct();

        /// <summary>
        /// What happened to each target tonight. "Ran" = at least one light frame
        /// was taken, which is what flats care about.
        /// </summary>
        public static IReadOnlyDictionary<int, TargetRunRecord> RunRecords() {
            var counts = LightCounts();
            lock (Gate) {
                return TargetIndices().ToDictionary(
                    i => i,
                    i => new TargetRunRecord(
                        Ran: counts.TryGetValue(i, out var c) && c.Values.Sum() > 0,
                        MechanicalPosition: Mechanical(i)));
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
                var blocks = TargetIndexByBlock.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.First().Key);
                return TargetIndices().ToDictionary(
                    i => i,
                    i => LightsByTarget.TryGetValue(i, out var logged) && logged.Count > 0
                        ? (IReadOnlyDictionary<string, int>)new Dictionary<string, int>(logged, StringComparer.OrdinalIgnoreCase)
                        : !blocks.TryGetValue(i, out var block) ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                        : SequenceTree.Descendants<SmartExposure>(block)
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
                    (i < DarkCarried.Length ? DarkCarried[i] : 0) + // taken before a restart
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
                        (i < FillCarried.Length ? FillCarried[i] : 0) + // taken before a restart
                        FillItems.Where(d => d.index == i)
                            .Sum(d => d.item.Items.OfType<TakeExposure>().Sum(t => t.ExposureCount)))).ToList();
                return new FillResult(fillRan, sets);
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
