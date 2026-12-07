using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SkyShare.Planner.Core {

    public static class PlanParser {
        public const int SupportedSchemaVersion = 1;

        private static readonly JsonSerializerOptions Options = new() {
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        public static NightPlan ParseFile(string path) => Parse(File.ReadAllText(path));

        public static NightPlan Parse(string json) {
            NightPlan? plan;
            try {
                plan = JsonSerializer.Deserialize<NightPlan>(json, Options);
            } catch (JsonException e) {
                throw new PlanException($"Plan is not valid JSON: {e.Message}");
            }
            if (plan is null) throw new PlanException("Plan file is empty");
            return plan;
        }
    }

    public enum Severity { Warning, Error }

    public sealed record PlanIssue(Severity Severity, string Message) {
        public override string ToString() => $"{Severity}: {Message}";
    }

    /// <summary>
    /// Semantic validation. Same rules as python/skyshare_plan.validate(),
    /// plus checks that need the acquisition PC (filter names, rotator).
    /// </summary>
    public static class PlanValidator {

        public static IReadOnlyList<PlanIssue> Validate(
            NightPlan plan,
            IEnumerable<string>? profileFilters = null,
            bool hasRotator = false,
            DateOnly? expectedNight = null,
            FilterResolver? filterResolver = null) {

            var issues = new List<PlanIssue>();
            void Err(string m) => issues.Add(new PlanIssue(Severity.Error, m));
            void Warn(string m) => issues.Add(new PlanIssue(Severity.Warning, m));

            if (plan.SchemaVersion != PlanParser.SupportedSchemaVersion)
                Err($"schema_version {plan.SchemaVersion} not supported (plugin understands {PlanParser.SupportedSchemaVersion})");

            if (!DateOnly.TryParseExact(plan.Night, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var night))
                Err($"night '{plan.Night}' must be YYYY-MM-DD");
            else if (expectedNight is { } en && night != en)
                Err($"plan is for night {plan.Night} but tonight is {PlanLocator.NightKey(en)}");

            if (plan.Targets.Count == 0 && plan.Darks.Sets.Count == 0) Err("plan has no targets or darks");
            if (plan.CameraTemperature is < -60 or > 40) Err("camera_temperature must be -60 to 40 °C");
            if (plan.CameraTemperature is { } ct && plan.Darks.Sets.Count > 0 && plan.Darks.Temperature is { } dt && Math.Abs(ct - dt) > 0.5)
                Warn($"camera_temperature {ct:0.#} °C differs from darks.temperature {dt:0.#} °C: the darks won't match the lights");
            if (plan.Flats.Count is < 1 or > 200) Err("flats.count must be 1-200");

            if (plan.Processing.Triage is not (null or "local" or "web" or "send" or "build"))
                Err($"processing.triage '{plan.Processing.Triage}' must be local, web, send, build or null");
            if (plan.Targets.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != plan.Targets.Count)
                Err("target names must be unique (they are SkyStack folder names)");

            // Filters are matched by meaning, not spelling: plan "H" is fine for a profile filter "Ha 7nm".
            var filters = profileFilters?.ToList();
            var resolver = filterResolver ?? FilterResolver.Default;

            for (int i = 0; i < plan.Targets.Count; i++) {
                var t = plan.Targets[i];
                var tag = $"target {i + 1} ({t.Name})";
                if (string.IsNullOrWhiteSpace(t.Name)) Err($"{tag}: name is empty");
                if (!Sexagesimal.TryParseRaHours(t.Ra, out _)) Err($"{tag}: bad ra '{t.Ra}'");
                if (!Sexagesimal.TryParseDecDegrees(t.Dec, out _)) Err($"{tag}: bad dec '{t.Dec}'");
                if (t.Rotation is < 0 or >= 360) Err($"{tag}: rotation must be 0-359.9");
                if (t.Start is not null && !Sexagesimal.TryParseHhMm(t.Start, out _)) Err($"{tag}: bad start '{t.Start}'");
                if (t.End is not null && !Sexagesimal.TryParseHhMm(t.End, out _)) Err($"{tag}: bad end '{t.End}'");
                if (t.Exposures.Count == 0) Err($"{tag}: no exposures");
                if (t.MaxFrames is < 1 or > 10000) Err($"{tag}: max_frames must be 1-10000");
                if (t.MaxHours is <= 0 or > 24) Err($"{tag}: max_hours must be 0-24");
                if (t.NextTargetAltitude is < 0 or > 90) Err($"{tag}: next_target_altitude must be 0-90");
                if (t.NextTargetAltitude is not null && i == plan.Targets.Count - 1)
                    Err($"{tag}: next_target_altitude is set but this is the last target");
                if (t.Cycle && t.End is null && t.MaxFrames is null && t.MaxHours is null && t.NextTargetAltitude is null)
                    Warn($"{tag}: cycles with no end, max_frames, max_hours or next_target_altitude - it will image until the altitude limit or dawn" +
                         (i < plan.Targets.Count - 1 ? ", and later targets may never start" : ""));

                foreach (var e in t.Exposures) {
                    var et = $"{tag}/{e.Filter}";
                    if (e.Exposure is <= 0 or > 3600) Err($"{et}: exposure must be 0-3600 s");
                    if (e.Count is < 1 or > 2000) Err($"{et}: count must be 1-2000");
                    if (e.Gain < -1 || e.Offset < -1) Err($"{et}: gain/offset must be >= -1");
                    if (e.Binning is < 1 or > 4) Err($"{et}: binning must be 1-4");
                    if (filters is not null && resolver.Resolve(e.Filter, filters) is null)
                        Err($"{et}: filter not in NINA profile (have: {string.Join(", ", filters)})");
                }
            }

            for (int i = 0; i < plan.Targets.Count; i++)
                if (plan.Targets[i].Client is { Length: > 64 })
                    Err($"target {i + 1} ({plan.Targets[i].Name}): client must be at most 64 characters");

            ValidateDarks(plan.Darks, Err);
            ValidateFill(plan, Err, Warn);

            // Order sanity: a target's start should not be before the previous target's end.
            // (Times wrap at midnight, so only warn - the sequence still runs.)
            for (int i = 1; i < plan.Targets.Count; i++) {
                var prev = plan.Targets[i - 1];
                var cur = plan.Targets[i];
                if (prev.End is null && cur.Start is not null)
                    Warn($"target {i} has no end time; target {i + 1} will start only after it finishes, regardless of its start time");
            }

            var rotations = plan.Targets.Select(t => Math.Round(t.Rotation, 1)).Distinct().Count();
            if (!hasRotator && rotations > 1)
                Warn($"{rotations} different rotations but no rotator connected - only flats matching the final orientation can be taken");

            return issues;
        }

        private static void ValidateFill(NightPlan plan, Action<string> err, Action<string> warn) {
            var f = plan.Fill;
            if (!FillPlanner.Modes.Contains(f.Mode)) {
                err($"fill.mode '{f.Mode}' must be {string.Join(", ", FillPlanner.Modes)}");
                return;
            }
            if (f.Mode == FillPlanner.None) return;
            if (plan.Targets.Count == 0)
                err("fill needs at least one target (a night with no targets is a calibration night: use darks)");
            if (!DarkPlanner.IsValidUntil(f.Until))
                err($"fill.until '{f.Until}' must be {string.Join(", ", DarkPlanner.UntilEvents)} or HH:MM");

            if (f.Mode == FillPlanner.TargetScheduler) {
                if (f.Sets.Count > 0) warn("fill.sets are ignored when the fill is target_scheduler");
            } else {
                if (f.Sets.Count == 0) err($"fill.sets is empty: say which {f.Mode} frames to take");
                for (int i = 0; i < f.Sets.Count; i++) {
                    var s = f.Sets[i];
                    var tag = $"fill set {i + 1}";
                    if (f.Mode == FillPlanner.Darks && s.Exposure is <= 0 or > 3600) err($"{tag}: exposure must be 0-3600 s");
                    if (s.Count is < 1 or > 2000) err($"{tag}: count must be 1-2000");
                    if (s.Gain < -1 || s.Offset < -1) err($"{tag}: gain/offset must be >= -1");
                    if (s.Binning is < 1 or > 4) err($"{tag}: binning must be 1-4");
                }
            }

            var last = plan.Targets.LastOrDefault();
            if (last is { Cycle: true, End: null, MaxFrames: null, MaxHours: null })
                warn($"the last target ({last.Name}) cycles with no end, max_frames or max_hours, so the fill only starts if it sets before dawn");
        }

        private static void ValidateDarks(DarkSettings d, Action<string> err) {
            if (!DarkPlanner.Orders.Contains(d.Order))
                err($"darks.order '{d.Order}' must be {string.Join(" or ", DarkPlanner.Orders)}");
            if (!DarkPlanner.IsValidUntil(d.Until))
                err($"darks.until '{d.Until}' must be {string.Join(", ", DarkPlanner.UntilEvents)} or HH:MM");
            if (d.Temperature is < -60 or > 40) err("darks.temperature must be -60 to 40 °C");
            for (int i = 0; i < d.Sets.Count; i++) {
                var s = d.Sets[i];
                var tag = $"dark set {i + 1}";
                if (s.Exposure is <= 0 or > 3600) err($"{tag}: exposure must be 0-3600 s");
                if (s.Count is < 1 or > 2000) err($"{tag}: count must be 1-2000");
                if (s.Gain < -1 || s.Offset < -1) err($"{tag}: gain/offset must be >= -1");
                if (s.Binning is < 1 or > 4) err($"{tag}: binning must be 1-4");
            }
        }
    }
}
