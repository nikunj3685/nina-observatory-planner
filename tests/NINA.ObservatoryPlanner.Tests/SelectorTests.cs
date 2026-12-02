using FluentAssertions;
using NINA.ObservatoryPlanner.Core;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace NINA.ObservatoryPlanner.Tests {

    [TestFixture]
    public class SelectorTests {

        /// <summary>The user's night: target 1 from dusk to 01:00, target 2 from 01:05 to 04:00, still safe after 04:00.</summary>
        private static (TargetSelector s, List<PlannerTarget> list, PlannerTarget t1, PlannerTarget t2) UserNight() {
            var t1 = TestData.Circumpolar("Target 1", frames: 100);
            t1.End = TestData.At(1, 0);
            var t2 = TestData.Circumpolar("Target 2", frames: 100);
            t2.Start = TestData.At(1, 5);
            t2.End = TestData.At(4, 0);
            return (TestData.Selector(), new List<PlannerTarget> { t1, t2 }, t1, t2);
        }

        /// <summary>
        /// The user's IC 443 mosaic: Panel 1 (further east) is above Panel 2 in the list and both start at 40° altitude, so
        /// Panel 2 opens a few minutes first and is imaged. The log says why Panel 1 was passed over and when it opens.
        /// </summary>
        [Test]
        public void The_log_says_why_a_higher_target_is_passed_over() {
            static PlannerTarget Panel(string name, double ra) {
                var t = TestData.Circumpolar(name, frames: 200);
                t.RaHours = ra;
                t.DecDegrees = 22.790555555555557;
                t.Start = new TimeConstraint { Enabled = true, By = ConstraintBy.Altitude, Altitude = 40 };
                return t;
            }

            var p1 = Panel("IC 443 Panel 1", 6.364833333333333);
            var p2 = Panel("IC 443 Panel 2", 6.286666666666665);
            var off = TestData.Circumpolar("Unchecked");
            off.Enabled = false;
            var list = new List<PlannerTarget> { off, p1, p2 };
            var s = TestData.Selector();

            var p2Opens = s.OpensAt(p2, TestData.Night(20)).Value;
            var d = s.Decide(list, p2Opens);
            d.Kind.Should().Be(DecisionKind.RunNow);
            d.Target.Should().BeSameAs(p2);

            var p1Opens = s.OpensAt(p1, p2Opens).Value;
            (p1Opens - p2Opens).Should().BeCloseTo(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1), "4.7 min of RA further east");
            var lines = s.PassedOver(list, p2, p2Opens);
            lines.Should().ContainSingle("unchecked targets are not reported");
            lines[0].Should().StartWith("IC 443 Panel 1 is not started: it is at 3").And.Contain("starts at 40° altitude")
                .And.EndWith($"opens at {p1Opens:HH:mm}");
        }

        [Test]
        public void Passed_over_reasons_cover_complete_and_skipped_targets() {
            var done = TestData.Circumpolar("Done", frames: 1);
            done.Exposures[0].Done = 1;
            var skipped = TestData.Circumpolar("Skipped");
            var chosen = TestData.Circumpolar("Chosen");
            var lines = TestData.Selector().PassedOver(new[] { done, skipped, chosen }, chosen, TestData.Night(22), new HashSet<Guid> { skipped.Id });
            lines.Should().Equal(
                "Done is not started: all its frames are taken",
                "Skipped is not started: it was skipped for the rest of tonight (reason logged earlier)");
        }

        [Test]
        public void Evening_runs_target_1() {
            var (s, list, t1, _) = UserNight();
            var d = s.Decide(list, TestData.Night(22));
            d.Kind.Should().Be(DecisionKind.RunNow);
            d.Target.Should().BeSameAs(t1);
        }

        [Test]
        public void A_frame_that_would_end_after_01_00_is_not_started() {
            var (s, _, t1, _) = UserNight();
            s.CanStartFrame(t1, TestData.Night(0, 50), TimeSpan.FromSeconds(300)).Should().BeTrue();
            s.CanStartFrame(t1, TestData.Night(0, 57), TimeSpan.FromSeconds(300)).Should().BeFalse();
        }

        [Test]
        public void Between_01_00_and_01_05_it_waits_for_target_2() {
            var (s, list, _, t2) = UserNight();
            var d = s.Decide(list, TestData.Night(1, 0).AddSeconds(30));
            d.Kind.Should().Be(DecisionKind.WaitUntil);
            d.Target.Should().BeSameAs(t2);
            d.At.Should().BeCloseTo(TestData.Night(1, 5), TimeSpan.FromMinutes(1));
        }

        [Test]
        public void At_01_06_it_runs_target_2() {
            var (s, list, _, t2) = UserNight();
            s.Decide(list, TestData.Night(1, 6)).Target.Should().BeSameAs(t2);
        }

        [Test]
        public void After_04_00_there_is_nothing_left_tonight() {
            var (s, list, _, _) = UserNight();
            s.Decide(list, TestData.Night(4, 1)).Kind.Should().Be(DecisionKind.NothingTonight);
        }

        [Test]
        public void List_order_is_priority() {
            var (s, _, t1, t2) = UserNight();
            t2.Start = new TimeConstraint();
            s.Decide(new List<PlannerTarget> { t2, t1 }, TestData.Night(22)).Target.Should().BeSameAs(t2);
        }

        [Test]
        public void Unchecked_complete_or_skipped_targets_are_ignored() {
            var (s, list, t1, t2) = UserNight();
            t2.Start = new TimeConstraint();
            t1.Enabled = false;
            s.Decide(list, TestData.Night(22)).Target.Should().BeSameAs(t2);
            t1.Enabled = true;
            t1.Exposures[0].Done = t1.Exposures[0].Count;
            s.Decide(list, TestData.Night(22)).Target.Should().BeSameAs(t2);
            s.Decide(list, TestData.Night(22), new HashSet<Guid> { t2.Id }).Kind.Should().NotBe(DecisionKind.RunNow);
        }

        [Test]
        public void Nothing_is_imaged_in_daylight() {
            var (s, list, _, _) = UserNight();
            s.IsDark(TestData.Night(15)).Should().BeFalse();
            s.Decide(list, TestData.Night(15)).Kind.Should().Be(DecisionKind.WaitUntil, "target 1 opens when it gets dark");
        }

        [Test]
        public void Start_at_altitude_waits_until_the_target_has_risen() {
            // M42 (RA 5.59 h, Dec −5.39°) rises late on an October night at this site.
            var m42 = new PlannerTarget {
                Name = "M42", RaHours = 5.588, DecDegrees = -5.39,
                Start = new TimeConstraint { Enabled = true, By = ConstraintBy.Altitude, Altitude = 30 },
                Exposures = new ObservableCollection<PlannerExposure> { new PlannerExposure { Count = 10 } }
            };
            var s = TestData.Selector();
            s.IsOpenAt(m42, TestData.Night(22)).Should().BeFalse();
            var d = s.Decide(new List<PlannerTarget> { m42 }, TestData.Night(22));
            d.Kind.Should().Be(DecisionKind.WaitUntil);
            s.Altitude(m42, d.At).Should().BeApproximately(30, 0.5);
        }

        [Test]
        public void End_at_altitude_stops_when_the_target_sets_below_it() {
            var t = TestData.Circumpolar("IC1396");
            t.RaHours = 21.672; t.DecDegrees = 57.567;
            t.End = new TimeConstraint { Enabled = true, By = ConstraintBy.Altitude, Altitude = 39 };
            var s = TestData.Selector();
            s.IsOpenAt(t, TestData.Night(22)).Should().BeTrue("high in the sky at 22:00");
            s.IsOpenAt(t, TestData.Night(5)).Should().BeFalse("below 39° and setting before dawn");
        }

        private static PlannerTarget SettingTarget() {
            var t = TestData.Circumpolar("IC 443");
            t.RaHours = 22; t.DecDegrees = 22.79; // 65° at 23:00, setting through 41° near 02:00 and 28° at 03:00
            return t;
        }

        [Test]
        public void A_window_that_ended_the_evening_before_stays_closed_in_the_early_morning() {
            // the log of 1 Dec: Start 21:51 and End 22:00 had passed; at 05:08 the target was still at 41° and setting, which an altitude
            // check read as "above the start altitude, so start"
            var s = TestData.Selector();
            var t = SettingTarget();
            t.Start = new TimeConstraint { Enabled = true, By = ConstraintBy.Altitude, Altitude = 39.9 };
            t.End = new TimeConstraint { Enabled = true, By = ConstraintBy.Altitude, Altitude = 41.4 };
            var early = TestData.Night(3);
            s.Altitude(t, early).Should().BeGreaterThan(0);
            s.IsOpenAt(t, early).Should().BeFalse("its end time tonight (when it set through 41.4°) has passed");
            s.WhyClosed(t, early).Should().Contain("window ended");

            var byTime = SettingTarget();
            byTime.Start = new TimeConstraint { Enabled = true, By = ConstraintBy.Time, Time = new TimeSpan(21, 51, 0) };
            byTime.End = new TimeConstraint { Enabled = true, By = ConstraintBy.Time, Time = new TimeSpan(22, 0, 0) };
            s.IsOpenAt(byTime, early).Should().BeFalse();
        }

        [Test]
        public void A_start_altitude_that_was_reached_earlier_tonight_stays_started_while_the_target_sets() {
            var s = TestData.Selector();
            var t = SettingTarget();
            t.Start = new TimeConstraint { Enabled = true, By = ConstraintBy.Altitude, Altitude = 60 };
            s.IsOpenAt(t, TestData.Night(20, 0)).Should().BeFalse("it has not reached 60° yet");
            s.IsOpenAt(t, TestData.Night(1)).Should().BeTrue("it passed 60° while rising: the start time is behind us, whatever it reads now");
        }

        [Test]
        public void An_end_altitude_on_the_rising_side_closes_the_window_before_the_meridian() {
            // RA 22 culminates near 23:00; an end altitude of 50° on the rising side is reached about 19:30
            var s = TestData.Selector();
            var t = SettingTarget();
            t.End = new TimeConstraint { Enabled = true, By = ConstraintBy.Altitude, Altitude = 50, Rising = true };
            var at = s.ConstraintTime(t, t.End, isStart: false, TestData.Night(21)).Value;
            at.Hour.Should().BeLessThan(21, "before the meridian, not the setting crossing after it");
            s.IsOpenAt(t, TestData.Night(22)).Should().BeFalse("the end time has passed");
            t.End.Rising = false;
            s.IsOpenAt(t, TestData.Night(22)).Should().BeTrue("on the setting side the same altitude ends the window after the meridian");
        }

        [Test]
        public void Only_the_switched_on_constraints_apply() {
            var s = TestData.Selector();
            var t = SettingTarget();
            t.Start = new TimeConstraint { Enabled = true, By = ConstraintBy.Time, Time = new TimeSpan(21, 51, 0) };
            t.End = new TimeConstraint { Enabled = false, By = ConstraintBy.Time, Time = new TimeSpan(22, 0, 0) };
            s.IsOpenAt(t, TestData.Night(22, 30)).Should().BeTrue("only the start is set: open after it, no end");

            t.Start.Enabled = false;
            t.End.Enabled = true;
            s.IsOpenAt(t, TestData.Night(21, 0)).Should().BeTrue("only the end is set: open until it");
            s.IsOpenAt(t, TestData.Night(22, 30)).Should().BeFalse();
        }
    }

    [TestFixture]
    public class ExposureOrderTests {

        private static PlannerTarget ThreeFilters(ExposureOrder order) => new() {
            Order = order,
            Exposures = new ObservableCollection<PlannerExposure> {
                new PlannerExposure { Filter = "Ha", Count = 2 }, new PlannerExposure { Filter = "OIII", Count = 1 }, new PlannerExposure { Filter = "SII", Count = 2 }
            }
        };

        private static List<string> Shoot(PlannerTarget t) {
            var shot = new List<string>();
            PlannerExposure last = null;
            while (ExposurePlanner.Next(t, last) is { } e) { e.Done++; shot.Add(e.Filter); last = e; }
            return shot;
        }

        [Test]
        public void Finish_each_row_first() =>
            Shoot(ThreeFilters(ExposureOrder.FinishEachRowFirst)).Should().Equal("Ha", "Ha", "OIII", "SII", "SII");

        [Test]
        public void Rotate_through_filters_skips_rows_that_are_done() =>
            Shoot(ThreeFilters(ExposureOrder.RotateThroughFilters)).Should().Equal("Ha", "OIII", "SII", "Ha", "SII");

        [Test]
        public void Unchecked_rows_are_not_shot() {
            var t = ThreeFilters(ExposureOrder.FinishEachRowFirst);
            t.Exposures[1].Enabled = false;
            Shoot(t).Should().Equal("Ha", "Ha", "SII", "SII");
        }

        [Test]
        public void Progress_and_remaining_time() {
            var t = ThreeFilters(ExposureOrder.FinishEachRowFirst);
            t.DelayBetween = 10;
            t.Exposures[0].Done = 1;
            t.TotalFrames.Should().Be(5);
            t.DoneFrames.Should().Be(1);
            t.Percent.Should().Be(20);
            t.HoursRemaining.Should().BeApproximately(4 * (120 + 10) / 3600.0, 1e-9);
        }
    }

    [TestFixture]
    public class GapPlanTests {

        [Test]
        public void Keep_tracking_only_stops_guiding() {
            var (wait, resume) = GapPlan.For(GapMountAction.KeepTracking, closeDome: true);
            wait.Should().Equal(GapStep.StopGuiding);
            resume.Should().BeEmpty();
        }

        [Test]
        public void Stop_tracking_and_park() {
            var (wait, resume) = GapPlan.For(GapMountAction.StopTrackingAndPark, closeDome: false);
            wait.Should().Equal(GapStep.StopGuiding, GapStep.StopTracking, GapStep.Park);
            resume.Should().Equal(GapStep.Unpark);
        }

        [Test]
        public void Stop_tracking_and_park_with_dome() {
            var (wait, resume) = GapPlan.For(GapMountAction.StopTrackingAndPark, closeDome: true);
            wait.Should().Equal(GapStep.StopGuiding, GapStep.StopTracking, GapStep.Park, GapStep.CloseDome);
            resume.Should().Equal(GapStep.OpenDome, GapStep.Unpark);
        }

        [Test]
        public void Find_home_never_closes_the_dome() {
            var (wait, resume) = GapPlan.For(GapMountAction.StopTrackingAndFindHome, closeDome: true);
            wait.Should().Equal(GapStep.StopGuiding, GapStep.StopTracking, GapStep.FindHome);
            resume.Should().BeEmpty();
        }
    }
}
