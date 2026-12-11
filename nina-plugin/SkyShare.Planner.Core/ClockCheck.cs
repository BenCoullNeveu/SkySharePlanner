using System;

namespace SkyShare.Planner.Core {

    /// <summary>Comparing clock times the way NINA's "Wait for Time" / "Loop until Time" store them.</summary>
    public static class ClockCheck {

        /// <summary>
        /// How far a sequence time may sit from its recomputed value before it counts as
        /// computed for another place. Twilight moves 1-2 minutes a day, so a sequence
        /// loaded the day before stays well inside this; a wrong location is hours off.
        /// </summary>
        public const double ToleranceMinutes = 15;

        /// <summary>Minutes between two times of day, the short way round midnight (0-720).</summary>
        public static double MinutesApart(TimeSpan a, TimeSpan b) {
            var d = Math.Abs((a - b).TotalMinutes) % 1440;
            return Math.Min(d, 1440 - d);
        }

        public static bool Differs(TimeSpan stored, TimeSpan expected) =>
            MinutesApart(stored, expected) > ToleranceMinutes;

        /// <summary>True when a profile location is the unset default (0°, 0°).</summary>
        public static bool LocationUnset(double latitude, double longitude) =>
            latitude == 0 && longitude == 0;
    }
}
