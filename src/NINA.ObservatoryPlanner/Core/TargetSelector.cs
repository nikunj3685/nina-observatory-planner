using System;
using System.Collections.Generic;
using System.Linq;

namespace NINA.ObservatoryPlanner.Core {

    public enum DecisionKind {
        /// <summary>Image this target now.</summary>
        RunNow,
        /// <summary>No target can run now, but one opens later tonight.</summary>
        WaitUntil,
        /// <summary>Nothing left to image tonight: run 4 End.</summary>
        NothingTonight
    }

    public sealed record Decision(DecisionKind Kind, PlannerTarget Target, DateTime At) {
        public static Decision Nothing(DateTime at) => new(DecisionKind.NothingTonight, null, at);
    }

    /// <summary>
    /// Picks what to image. Checked targets run top to bottom (list order is priority); a target can run while it is
    /// above the horizon, it is dark enough, and its Start at / End at window is open.
    /// </summary>
    public class TargetSelector {
        private readonly Site site;
        private readonly PlannerOptions options;
        private static readonly TimeSpan ScanStep = TimeSpan.FromMinutes(1);

        public TargetSelector(Site site, PlannerOptions options) {
            this.site = site;
            this.options = options;
        }

        /// <summary>Local → UTC. The PC's time zone by default; tests use a fixed offset.</summary>
        public Func<DateTime, DateTime> ToUtc { get; set; } = local => local.ToUniversalTime();

        public double Altitude(PlannerTarget t, DateTime local) => Sky.Altitude(t.RaHours, t.DecDegrees, site, DateTime.SpecifyKind(ToUtc(local), DateTimeKind.Utc));

        public double SunAltitude(DateTime local) => Sky.SunAltitude(site, DateTime.SpecifyKind(ToUtc(local), DateTimeKind.Utc));

        /// <summary>Dark enough to image: the Sun is below the Night setting, or that setting is off.</summary>
        public bool IsDark(DateTime local) => !options.NightLimitEnabled || SunAltitude(local) <= SunLimits.Altitude(options.NightLimit);

        private bool IsSetting(PlannerTarget t, DateTime local) => Altitude(t, local.AddMinutes(5)) < Altitude(t, local);

        private readonly Dictionary<(DateTime Night, double Ra, double Dec, double Altitude, bool Rising), DateTime?> crossings = new();

        /// <summary>
        /// When the target passes <paramref name="altitude"/> in the night that contains <paramref name="local"/> (rising for a start,
        /// setting for an end), or null when it does not tonight. Worked out once per night and target.
        /// </summary>
        private DateTime? CrossingTonight(PlannerTarget t, double altitude, bool rising, DateTime local) {
            var night = NightTime.NightStart(local);
            var key = (night, t.RaHours, t.DecDegrees, altitude, rising);
            if (!crossings.TryGetValue(key, out var at)) {
                at = NightPlan.Crossing(x => Altitude(t, x), altitude, night, night.AddDays(1), rising);
                crossings[key] = at;
            }
            return at;
        }

        /// <summary>
        /// The moment tonight when the Start at / End at of <paramref name="t"/> happens, as a clock time: the typed time, or for
        /// an altitude the time the target rises (start) or sets (end) through it. Null when it never reaches that altitude tonight.
        /// The window is judged by these times, not by the live altitude: a target is at the same altitude twice a night, and an
        /// altitude read at 05:00 says nothing about a start at 21:51 that has passed.
        /// </summary>
        public DateTime? ConstraintTime(PlannerTarget t, TimeConstraint c, bool isStart, DateTime local) =>
            c.By == ConstraintBy.Time ? NightTime.At(c.Time, local) : CrossingTonight(t, c.Altitude, rising: isStart, local);

        /// <summary>Only the constraints that are switched on count; each one is a clock time tonight.</summary>
        private bool StartPassed(PlannerTarget t, DateTime local, double alt) {
            if (!t.Start.Enabled) { return true; }
            // an altitude never reached tonight leaves nothing to compare a time with: the target is either always above it or always below it
            return ConstraintTime(t, t.Start, isStart: true, local) is DateTime at ? local >= at : alt >= t.Start.Altitude;
        }

        private bool EndPassed(PlannerTarget t, DateTime local, double alt) {
            if (!t.End.Enabled) { return false; }
            return ConstraintTime(t, t.End, isStart: false, local) is DateTime at ? local >= at : alt < t.End.Altitude && IsSetting(t, local);
        }

        public bool IsOpenAt(PlannerTarget t, DateTime local) {
            if (!IsDark(local)) { return false; }
            var alt = Altitude(t, local);
            if (alt <= 0) { return false; }
            return StartPassed(t, local, alt) && !EndPassed(t, local, alt);
        }

        /// <summary>Why <paramref name="t"/> cannot be imaged at <paramref name="local"/>, or null when its window is open.</summary>
        public string WhyClosed(PlannerTarget t, DateTime local) {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (!IsDark(local)) { return "it is not dark enough yet"; }
            var alt = Altitude(t, local);
            if (alt <= 0) { return "it is below the horizon"; }

            if (!StartPassed(t, local, alt)) {
                var at = ConstraintTime(t, t.Start, isStart: true, local);
                if (t.Start.By == ConstraintBy.Time) { return string.Format(inv, "it starts at {0:HH:mm}", at); }
                return at is DateTime a
                    ? string.Format(inv, "it is at {0:0.0}° and starts at {1:0.#}° altitude ({2:HH:mm})", alt, t.Start.Altitude, a)
                    : string.Format(inv, "it is at {0:0.0}° and starts at {1:0.#}° altitude", alt, t.Start.Altitude);
            }
            if (EndPassed(t, local, alt)) {
                var at = ConstraintTime(t, t.End, isStart: false, local);
                if (t.End.By == ConstraintBy.Time) { return string.Format(inv, "its window ended at {0:HH:mm}", at); }
                return at is DateTime a
                    ? string.Format(inv, "its window ended at {0:HH:mm}, when it set to its end altitude of {1:0.#}° (now {2:0.0}°)", a, t.End.Altitude, alt)
                    : string.Format(inv, "it has set below its end altitude of {0:0.#}° (now {1:0.0}°)", t.End.Altitude, alt);
            }
            return null;
        }

        /// <summary>The first minute tonight after <paramref name="local"/> at which the window of <paramref name="t"/> opens.</summary>
        public DateTime? OpensAt(PlannerTarget t, DateTime local) {
            var end = NightTime.NightEnd(local);
            for (var at = local + ScanStep; at < end; at += ScanStep) {
                if (IsOpenAt(t, at)) { return at; }
            }
            return null;
        }

        /// <summary>
        /// For the log: why each checked target above <paramref name="chosen"/> in the list is not the one imaged at
        /// <paramref name="local"/>. Unchecked targets are left out.
        /// </summary>
        public IReadOnlyList<string> PassedOver(IEnumerable<PlannerTarget> targets, PlannerTarget chosen, DateTime local, ISet<Guid> skipTonight = null) {
            var lines = new List<string>();
            foreach (var t in targets) {
                if (ReferenceEquals(t, chosen) || t.Id == chosen?.Id) { break; }
                if (!t.Enabled) { continue; }

                string why;
                if (t.IsComplete) {
                    why = "all its frames are taken";
                } else if (t.TotalFrames == 0) {
                    why = "it has no exposures to take";
                } else if (skipTonight != null && skipTonight.Contains(t.Id)) {
                    why = "it was skipped for the rest of tonight (reason logged earlier)";
                } else {
                    why = WhyClosed(t, local);
                    if (why == null) { continue; }
                    var opens = OpensAt(t, local);
                    // with the Night setting off a target can "open" in daylight: that is not tonight
                    why += opens is DateTime o && SunAltitude(o) < 0 ? $"; opens at {o:HH:mm}" : "; it does not open again tonight";
                }
                lines.Add($"{t.Name} is not started: {why}");
            }
            return lines;
        }

        /// <summary>Like NINA's Loop Until Time: a frame is only started if the window is still open when it ends.</summary>
        public bool CanStartFrame(PlannerTarget t, DateTime local, TimeSpan duration) => IsOpenAt(t, local) && IsOpenAt(t, local + duration);

        private static bool Eligible(PlannerTarget t, ISet<Guid> skip) => t.Enabled && !t.IsComplete && t.TotalFrames > 0 && (skip == null || !skip.Contains(t.Id));

        public Decision Decide(IEnumerable<PlannerTarget> targets, DateTime now, ISet<Guid> skipTonight = null) {
            var candidates = targets.Where(t => Eligible(t, skipTonight)).ToList();
            foreach (var t in candidates) {
                if (IsOpenAt(t, now)) { return new Decision(DecisionKind.RunNow, t, now); }
            }
            // The earliest moment tonight at which any candidate opens. List order breaks ties.
            var end = NightTime.NightEnd(now);
            for (var at = now + ScanStep; at < end; at += ScanStep) {
                foreach (var t in candidates) {
                    if (IsOpenAt(t, at)) { return new Decision(DecisionKind.WaitUntil, t, at); }
                }
            }
            return Decision.Nothing(now);
        }
    }

    public static class ExposurePlanner {
        /// <summary>
        /// The next exposure row to shoot. Finish each row first: the first row with frames left.
        /// Rotate through filters: the next row with frames left after the one shot last.
        /// </summary>
        /// <summary>
        /// Light frames already taken with this row's filter, exposure time and binning, over all rows of the target that share
        /// them (NINA counts frames per such combination).
        /// </summary>
        /// <summary>
        /// Light frames of this target taken like <paramref name="e"/> (filter, exposure, binning): NINA's $$FRAMENR$$ continues
        /// from it. <paramref name="anyFilter"/>: no filter wheel (a colour camera), so every row has the same filter whatever it says.
        /// </summary>
        public static int FramesTakenLike(PlannerTarget t, PlannerExposure e, bool anyFilter = false) =>
            t.Exposures.Where(x => x.Type == ExposureType.Light && (anyFilter || string.Equals(x.Filter, e.Filter, StringComparison.OrdinalIgnoreCase))
                                   && x.ExposureTime == e.ExposureTime && x.Binning == e.Binning).Sum(x => x.Done);

        public static PlannerExposure Next(PlannerTarget t, PlannerExposure last) {
            var rows = t.Exposures.Where(e => e.Enabled && e.ExposureTime >= 0).ToList();
            if (t.Order == ExposureOrder.FinishEachRowFirst || last == null) {
                return rows.FirstOrDefault(e => e.Remaining > 0);
            }
            var start = rows.IndexOf(last);
            for (int i = 1; i <= rows.Count; i++) {
                var e = rows[(start + i) % rows.Count];
                if (e.Remaining > 0) { return e; }
            }
            return null;
        }
    }

    public enum GapStep { StopGuiding, StopTracking, Park, FindHome, CloseDome, OpenDome, Unpark }

    /// <summary>Between targets: the single place that turns the setting into steps (the panel shows the same list).</summary>
    public static class GapPlan {
        public static (IReadOnlyList<GapStep> Wait, IReadOnlyList<GapStep> Resume) For(GapMountAction mount, bool closeDome) {
            var parked = mount == GapMountAction.StopTrackingAndPark;
            var dome = parked && closeDome;
            var wait = new List<GapStep> { GapStep.StopGuiding };
            var resume = new List<GapStep>();
            if (mount == GapMountAction.StopTrackingAndPark) { wait.Add(GapStep.StopTracking); wait.Add(GapStep.Park); }
            if (mount == GapMountAction.StopTrackingAndFindHome) { wait.Add(GapStep.StopTracking); wait.Add(GapStep.FindHome); }
            if (dome) { wait.Add(GapStep.CloseDome); resume.Add(GapStep.OpenDome); }
            if (parked) { resume.Add(GapStep.Unpark); }
            return (wait, resume);
        }
    }
}
