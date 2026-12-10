using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace NINA.ObservatoryPlanner.Core {

    /// <summary>One stretch of imaging in the preview: the target, from when to when, and what it takes.</summary>
    public sealed record PreviewRun(PlannerTarget Target, DateTime Start, DateTime End, int Frames, string Why, string Ended);

    /// <summary>A stretch with nothing to image: the planner waits for <see cref="Next"/> to open.</summary>
    public sealed record PreviewWait(DateTime From, DateTime To, PlannerTarget Next);

    /// <summary>A target that is skipped or cannot finish, in words.</summary>
    public sealed record PreviewNote(PlannerTarget Target, string Text);

    /// <summary>One row of the timeline: the target, when its window is open tonight, and the runs inside it.</summary>
    public sealed record PreviewRow(PlannerTarget Target, int Number, IReadOnlyList<(DateTime From, DateTime To)> Open, IReadOnlyList<PreviewRun> Runs);

    /// <summary>
    /// How the night would run for the ticked targets: the same choice the planner makes (<see cref="TargetSelector.Decide"/>, a frame only
    /// starts when it ends inside the window), played forward minute by minute on copies of the targets. An estimate: weather, a safety
    /// monitor going unsafe, autofocus and slow slews are not known, so a set time per target is allowed for slew, centering and guiding.
    /// </summary>
    public sealed class NightPreview {
        /// <summary>As in the planner: a frame takes its exposure plus about this much to download and save.</summary>
        public static readonly TimeSpan FrameOverhead = TimeSpan.FromSeconds(10);
        /// <summary>Slew, center and start guiding at the start of each target.</summary>
        public static readonly TimeSpan DefaultSetup = TimeSpan.FromMinutes(3);

        public NightPlan Night { get; private set; }
        public DateTime From { get; private set; }
        public DateTime To { get; private set; }
        /// <summary>When it is dark enough to image tonight (the Night setting of the Options), from the first to the last dark minute.</summary>
        public DateTime DarkFrom { get; private set; }
        public DateTime DarkTo { get; private set; }
        public DateTime Begin { get; private set; }
        public bool FromNow { get; private set; }
        public TimeSpan Setup { get; private set; }
        public IReadOnlyList<PreviewRow> Rows { get; private set; } = Array.Empty<PreviewRow>();
        public IReadOnlyList<PreviewRun> Runs { get; private set; } = Array.Empty<PreviewRun>();
        public IReadOnlyList<PreviewWait> Waits { get; private set; } = Array.Empty<PreviewWait>();
        public IReadOnlyList<PreviewNote> Notes { get; private set; } = Array.Empty<PreviewNote>();
        public TimeSpan Imaging { get; private set; }
        public TimeSpan Dark { get; private set; }
        public bool HasTargets { get; private set; }
        /// <summary>Every ticked target has all its frames by the end of the night (nothing is left over).</summary>
        public bool AllDone { get; private set; }

        public TimeSpan Idle => Dark > Imaging ? Dark - Imaging : TimeSpan.Zero;

        public static NightPreview Build(IEnumerable<PlannerTarget> targets, TargetSelector selector, NightPlan night, DateTime? fromNow = null, TimeSpan? setup = null) {
            var p = new NightPreview { Night = night, Setup = setup ?? DefaultSetup };
            (p.DarkFrom, p.DarkTo) = DarkSpan(selector, night);
            p.From = p.DarkFrom.AddMinutes(-30);
            p.To = p.DarkTo.AddMinutes(30);
            p.Dark = p.DarkTo - p.DarkFrom;

            var real = targets.Where(t => t.Enabled && t.TotalFrames > 0).ToList();
            p.HasTargets = real.Count > 0;
            // copies: the preview takes frames from them, the real progress stays as it is
            var sim = targets.Select(t => { var c = t.Clone(keepProgress: true); c.Id = t.Id; return c; }).ToList();
            var byId = sim.ToDictionary(t => t.Id);

            var begin = p.DarkFrom; // the night starts when the Sun is below the Night setting
            if (fromNow is DateTime n && n > begin) { begin = n; p.FromNow = true; }
            p.Begin = begin;
            var stop = p.DarkTo;
            var skip = new HashSet<Guid>();
            var runs = new List<PreviewRun>();
            var waits = new List<PreviewWait>();
            var notes = new List<PreviewNote>();
            var now = begin;

            for (var guard = 0; guard < 400 && now < stop.AddHours(3); guard++) {
                var d = selector.Decide(sim, now, skip);
                if (d.Kind == DecisionKind.NothingTonight) { break; }
                if (d.Kind == DecisionKind.WaitUntil) {
                    if (d.At >= stop) { break; }
                    waits.Add(new PreviewWait(now, d.At, d.Target));
                    now = d.At;
                    continue;
                }

                var t = d.Target;
                var first = ExposurePlanner.Next(t, null);
                if (first != null && !selector.CanStartFrame(t, now, TimeSpan.FromSeconds(first.ExposureTime) + FrameOverhead)) {
                    skip.Add(t.Id);
                    notes.Add(new PreviewNote(byId[t.Id], "is skipped: its window is too short for one more frame"));
                    continue;
                }

                var start = now;
                var setupTime = t.IsCalibrationOnly ? TimeSpan.Zero : p.Setup;
                now += setupTime + TimeSpan.FromSeconds(t.DelayFirst);
                PlannerExposure last = null;
                var frames = 0;
                string ended = null;
                while (true) {
                    var e = ExposurePlanner.Next(t, last);
                    if (e == null) { break; }
                    var duration = TimeSpan.FromSeconds(e.ExposureTime) + FrameOverhead;
                    if (!selector.CanStartFrame(t, now, duration)) { ended = WindowEnded(selector, t, e, now, duration, p.DarkTo); break; }
                    now += duration + TimeSpan.FromSeconds(t.DelayBetween);
                    e.Done++;
                    last = e;
                    frames++;
                }
                ended ??= string.Format(CultureInfo.InvariantCulture, "Stopped at {0:HH:mm}: all its frames are taken.", now);
                if (frames == 0) {
                    skip.Add(t.Id);
                    notes.Add(new PreviewNote(byId[t.Id], "is skipped: no frame fits in its window"));
                    now = start;
                    continue;
                }
                runs.Add(new PreviewRun(t, start, now, frames, Why(t, selector, start), ended));
            }

            p.Runs = runs.Select(r => r with { Target = real.FirstOrDefault(x => x.Id == r.Target.Id) ?? r.Target }).ToList();
            p.Waits = waits.Select(w => w with { Next = real.FirstOrDefault(x => x.Id == w.Next.Id) ?? w.Next }).ToList();
            p.Imaging = TimeSpan.FromTicks(runs.Sum(r => (r.End - r.Start).Ticks));

            // rows: when each ticked target is open, in list order
            var rows = new List<PreviewRow>();
            var number = 0;
            foreach (var t in targets) {
                number++;
                if (!t.Enabled || t.TotalFrames == 0) { continue; }
                var open = t.IsComplete ? new List<(DateTime From, DateTime To)>() : OpenIntervals(selector, t, p.From, p.To);
                rows.Add(new PreviewRow(t, number, open, p.Runs.Where(r => r.Target.Id == t.Id).ToList()));
            }
            p.Rows = rows;

            // a target that was imaged and then ran out of window is not "skipped": that is how its window ends
            notes.RemoveAll(n => n.Text.StartsWith("is skipped", StringComparison.Ordinal) && rows.Any(r => r.Target.Id == n.Target.Id && r.Runs.Count > 0));

            // what does not happen: skipped targets, and frames left after tonight
            foreach (var row in rows) {
                var t = row.Target;
                var c = byId[t.Id];
                if (t.IsComplete) { continue; }
                if (row.Runs.Count == 0) {
                    var inv = CultureInfo.InvariantCulture;
                    if (row.Open.Count == 0) {
                        var top = night.Highest(t.RaHours, t.DecDegrees);
                        notes.Add(new PreviewNote(t, "is not imaged: " + (selector.WhyClosed(t, top.At) ?? "it is never open tonight")));
                    } else if (!notes.Any(x => x.Target.Id == t.Id)) {
                        notes.Add(new PreviewNote(t, string.Format(inv, "is not reached: the targets above it use its window ({0:HH:mm} to {1:HH:mm})", row.Open[0].From, row.Open[^1].To)));
                    }
                } else if (!c.IsComplete) {
                    var left = c.TotalFrames - c.DoneFrames;
                    notes.Add(new PreviewNote(t, string.Format(CultureInfo.InvariantCulture, "has {0} frames ({1:0.#} h) left after tonight", left, c.HoursRemaining)));
                }
            }
            p.Notes = notes;
            p.AllDone = sim.Where(t => t.Enabled && t.TotalFrames > 0).All(t => t.IsComplete);
            return p;
        }

        /// <summary>First and last minute of the night in which the Sun is low enough, by the Night setting (or the whole night when it is off).</summary>
        private static (DateTime From, DateTime To) DarkSpan(TargetSelector selector, NightPlan night) {
            DateTime? from = null, to = null;
            for (var at = night.From; at <= night.To; at += TimeSpan.FromMinutes(2)) {
                if (!selector.IsDark(at)) { continue; }
                from ??= at;
                to = at;
            }
            return (from ?? night.From, to ?? night.To);
        }

        /// <summary>Why a target stops: the next frame would finish after its window closes (the time the window closes is looked up).</summary>
        private static string WindowEnded(TargetSelector selector, PlannerTarget t, PlannerExposure e, DateTime now, TimeSpan duration, DateTime darkTo) {
            var inv = CultureInfo.InvariantCulture;
            DateTime? closes = null;
            for (var at = now; at <= darkTo.AddMinutes(1); at += TimeSpan.FromMinutes(1)) {
                if (!selector.IsOpenAt(t, at)) { closes = at; break; }
            }
            return closes is DateTime c
                ? string.Format(inv, "Stopped at {0:HH:mm}: the next {1:0.#} s frame would finish at {2:HH:mm}, after its window closes at {3:HH:mm}.", now, e.ExposureTime, now + duration, c)
                : string.Format(inv, "Stopped at {0:HH:mm}: the next {1:0.#} s frame would finish at {2:HH:mm}, after its window closes.", now, e.ExposureTime, now + duration);
        }

        private static string Why(PlannerTarget t, TargetSelector selector, DateTime at) {
            var inv = CultureInfo.InvariantCulture;
            var parts = new List<string>();
            if (t.Start.Enabled && selector.ConstraintTime(t, t.Start, isStart: true, at) is DateTime s) {
                parts.Add(string.Format(inv, "starts at {0:HH:mm}{1}", s, t.Start.By == ConstraintBy.Altitude ? string.Format(inv, " ({0:0.#}°)", t.Start.Altitude) : ""));
            }
            if (t.End.Enabled && selector.ConstraintTime(t, t.End, isStart: false, at) is DateTime e) {
                parts.Add(string.Format(inv, "ends at {0:HH:mm}{1}", e, t.End.By == ConstraintBy.Altitude ? string.Format(inv, " ({0:0.#}°)", t.End.Altitude) : ""));
            }
            return parts.Count == 0 ? "Window: no start or end set, so while it is dark and above the horizon" : "Window: " + string.Join(", ", parts);
        }

        private static List<(DateTime From, DateTime To)> OpenIntervals(TargetSelector selector, PlannerTarget t, DateTime from, DateTime to) {
            var list = new List<(DateTime, DateTime)>();
            DateTime? openedAt = null;
            var step = TimeSpan.FromMinutes(2);
            for (var at = from; at <= to; at += step) {
                var open = selector.IsOpenAt(t, at);
                if (open && openedAt == null) { openedAt = at; }
                if (!open && openedAt != null) { list.Add((openedAt.Value, at)); openedAt = null; }
            }
            if (openedAt != null) { list.Add((openedAt.Value, to)); }
            return list;
        }

        public static string Duration(TimeSpan d) => d.TotalHours >= 1 ? string.Format(CultureInfo.InvariantCulture, "{0} h {1:00} min", (int)d.TotalHours, d.Minutes) : string.Format(CultureInfo.InvariantCulture, "{0} min", Math.Max(0, (int)Math.Round(d.TotalMinutes)));
    }
}
