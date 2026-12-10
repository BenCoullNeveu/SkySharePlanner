using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SkyShare.Planner.Core {

    /// <summary>
    /// Tonight's progress, saved next to the plan ("&lt;night&gt;_&lt;client&gt;.progress.json")
    /// while the night runs. If NINA restarts mid-session (Windows update, crash, power),
    /// Load Plan reads it back for the same plan, so frame limits, flats and the session
    /// manifest count the whole night and not only the part after the restart.
    /// </summary>
    public sealed class SessionProgress {
        public const string Suffix = ".progress.json";

        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        /// <summary>Plan file name this progress belongs to.</summary>
        [JsonPropertyName("plan")] public string Plan { get; set; } = "";
        [JsonPropertyName("night")] public string Night { get; set; } = "";
        [JsonPropertyName("saved_utc")] public DateTime SavedUtc { get; set; }
        /// <summary>How many times tonight's session was resumed after a restart.</summary>
        [JsonPropertyName("resumed")] public int Resumed { get; set; }
        /// <summary>Per plan target name.</summary>
        [JsonPropertyName("targets")] public Dictionary<string, TargetProgress> Targets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Frames taken per plan dark set (plan order).</summary>
        [JsonPropertyName("dark_frames")] public List<int> DarkFrames { get; set; } = new();
        /// <summary>Frames taken per darks/bias fill set (plan order).</summary>
        [JsonPropertyName("fill_frames")] public List<int> FillFrames { get; set; } = new();
        [JsonPropertyName("fill_ran")] public bool FillRan { get; set; }

        [JsonIgnore] public int LightsTotal => Targets.Values.Sum(t => t.LightsTotal);
        [JsonIgnore] public bool IsEmpty => LightsTotal == 0 && DarkFrames.Sum() == 0 && FillFrames.Sum() == 0 && !FillRan;

        /// <summary>"2026-11-07_Jane.plan.json" → "2026-11-07_Jane.progress.json"</summary>
        public static string FileName(string planFileName) =>
            planFileName.EndsWith(PlanLocator.Suffix, StringComparison.OrdinalIgnoreCase)
                ? planFileName[..^PlanLocator.Suffix.Length] + Suffix
                : planFileName + Suffix;

        /// <summary>True when this was saved for the same plan file and night.</summary>
        public bool Matches(string planFileName, string night) =>
            string.Equals(Plan, planFileName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Night, night, StringComparison.Ordinal);

        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

        public string ToJson() => JsonSerializer.Serialize(this, Json);

        /// <summary>Null when the text isn't a readable progress file.</summary>
        public static SessionProgress? Parse(string json) {
            try {
                var p = JsonSerializer.Deserialize<SessionProgress>(json);
                if (p is null) return null;
                // Keep lookups case-insensitive after deserializing.
                p.Targets = new Dictionary<string, TargetProgress>(p.Targets ?? new(), StringComparer.OrdinalIgnoreCase);
                foreach (var t in p.Targets.Values)
                    t.Lights = new Dictionary<string, int>(t.Lights ?? new(), StringComparer.OrdinalIgnoreCase);
                p.DarkFrames ??= new();
                p.FillFrames ??= new();
                return p;
            } catch (JsonException) {
                return null;
            }
        }

        /// <summary>One line for Discord: "StDr 36 for Jane: 190 lights; Auriga: 12 lights".</summary>
        public string Describe() {
            var parts = Targets.Where(t => t.Value.LightsTotal > 0)
                               .Select(t => $"{t.Key}: {t.Value.LightsTotal} light(s)").ToList();
            if (DarkFrames.Sum() > 0) parts.Add($"{DarkFrames.Sum()} dark(s)");
            if (FillFrames.Sum() > 0) parts.Add($"{FillFrames.Sum()} fill frame(s)");
            return parts.Count == 0 ? "no frames yet" : string.Join("; ", parts);
        }
    }

    public sealed class TargetProgress {
        /// <summary>Light frames per filter.</summary>
        [JsonPropertyName("lights")] public Dictionary<string, int> Lights { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Rotator mechanical position the lights were taken at (for flats).</summary>
        [JsonPropertyName("rotator_mechanical")] public double? Mechanical { get; set; }
        /// <summary>From the first to the last light frame, for the max_hours limit.</summary>
        [JsonPropertyName("seconds_on_target")] public double SecondsOnTarget { get; set; }
        /// <summary>A frame/hour/altitude limit already stopped this target.</summary>
        [JsonPropertyName("limit_reached")] public bool LimitReached { get; set; }

        [JsonIgnore] public int LightsTotal => Lights.Values.Sum();
    }
}
