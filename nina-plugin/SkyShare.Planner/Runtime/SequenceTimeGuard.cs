using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NINA.Core.Utility;
using NINA.Sequencer;
using NINA.Sequencer.Conditions;
using NINA.Sequencer.Container;
using NINA.Sequencer.Trigger;
using NINA.Sequencer.Utility.DateTimeProvider;
using SkyShare.Planner.Core;

namespace SkyShare.Planner.Runtime {

    /// <summary>
    /// Catches sequence times NINA worked out for the wrong place.
    ///
    /// NINA fixes the clock time of every "Wait for Time" / "Loop until Time" that follows
    /// a sun event (sunset, dusk, dawn, sunrise...) when the sequence is loaded, from the
    /// profile active at that moment. If NINA started under another profile (one without
    /// the observatory location) and the sequence's Switch Profile then moved to the right
    /// one, those times stay computed for 0°, 0°: on 2026-12-10 "dawn" was 22:34 instead of
    /// 06:01, so imaging stopped and flats ran before midnight.
    ///
    /// At Load Plan this compares each such time with what its source gives for the active
    /// profile now, and re-selects the source where they differ, which makes NINA compute
    /// the time again. Works by reflection, so other plugins' items with the same
    /// SelectedProvider / Hours / Minutes / Seconds shape are covered too.
    /// </summary>
    public static class SequenceTimeGuard {

        public sealed record Change(string Item, string Source, TimeSpan Was, TimeSpan Now, bool Fixed);

        public static async Task<List<Change>> Check(ISequenceContainer root) {
            var changes = new List<Change>();
            foreach (var entity in Entities(root)) {
                try {
                    var change = await CheckOne(entity);
                    if (change != null) changes.Add(change);
                } catch (Exception e) {
                    Logger.Warning($"[SkyShare] time check skipped {entity.Name}: {e.Message}");
                }
            }
            return changes;
        }

        private static async Task<Change?> CheckOne(ISequenceEntity entity) {
            var type = entity.GetType();
            var selected = type.GetProperty("SelectedProvider");
            if (selected?.CanWrite != true || selected.GetValue(entity) is not IDateTimeProvider provider) return null;
            if (type.GetProperty("HasFixedTimeProvider")?.GetValue(entity) is not true) return null; // a typed-in clock time
            var stored = Stored(entity);
            if (stored is null) return null;

            DateTime expected;
            try {
                var offset = type.GetProperty("MinutesOffset")?.GetValue(entity) is int m ? m : 0;
                expected = provider.GetDateTime(entity) + TimeSpan.FromMinutes(offset);
            } catch (Exception) {
                return null; // no such event tonight (e.g. no astronomical dawn); NINA reports that itself
            }
            if (!ClockCheck.Differs(stored.Value, expected.TimeOfDay)) return null;

            // Re-assigning the same source runs NINA's own UpdateTime with the active profile.
            await SequenceTree.OnUiThread(() => selected.SetValue(entity, provider));
            var now = Stored(entity) ?? stored.Value;
            var name = string.IsNullOrWhiteSpace(entity.Name) ? type.Name : entity.Name;
            return new Change(name, provider.Name ?? provider.GetType().Name, stored.Value, now,
                              !ClockCheck.Differs(now, expected.TimeOfDay));
        }

        private static TimeSpan? Stored(ISequenceEntity entity) {
            var type = entity.GetType();
            int? Get(string p) => type.GetProperty(p)?.GetValue(entity) as int?;
            var h = Get("Hours"); var m = Get("Minutes"); var s = Get("Seconds");
            if (h is null || m is null) return null;
            return new TimeSpan(h.Value, m.Value, s ?? 0);
        }

        /// <summary>Every instruction, condition and trigger in the sequence.</summary>
        private static IEnumerable<ISequenceEntity> Entities(ISequenceContainer container) {
            yield return container;
            if (container is IConditionable c)
                foreach (var condition in c.Conditions.ToList()) yield return condition;
            if (container is ITriggerable t)
                foreach (var trigger in t.Triggers.ToList()) yield return trigger;
            foreach (var item in container.Items.ToList()) {
                if (item is ISequenceContainer child)
                    foreach (var e in Entities(child)) yield return e;
                else
                    yield return item;
            }
        }

        public static string Describe(Change c) => $"{c.Item} ({c.Source}) {c.Was:hh\\:mm} → {c.Now:hh\\:mm}";
    }
}
