using FluentAssertions;
using NINA.ObservatoryPlanner.Core;
using NUnit.Framework;
using System;
using System.Collections.ObjectModel;
using System.Linq;

namespace NINA.ObservatoryPlanner.Tests {

    /// <summary>The Night preview plays the planner's own choice forward on copies of the targets (1 October 2026, 45.5° N).</summary>
    [TestFixture]
    public class NightPreviewTests {
        private static NightPlan Night() => NightPlan.For(TestData.Site, TestData.Night(15), TestData.Utc);

        private static PlannerTarget Circumpolar(string name, int frames, double exposure = 300) => TestData.Circumpolar(name, frames, exposure);

        private static NightPreview Build(params PlannerTarget[] targets) => NightPreview.Build(targets, TestData.Selector(), Night());

        [Test]
        public void One_target_is_imaged_from_dark_until_its_frames_are_taken() {
            var t = Circumpolar("Polar", 10);
            var p = Build(t);

            p.Runs.Should().ContainSingle();
            var run = p.Runs[0];
            run.Target.Should().BeSameAs(t);
            run.Frames.Should().Be(10);
            run.Start.Should().BeCloseTo(p.DarkFrom, TimeSpan.FromMinutes(2), "it starts as soon as it is dark enough");
            (run.End - run.Start).Should().BeCloseTo(NightPreview.DefaultSetup + TimeSpan.FromSeconds(10 * (300 + 10)), TimeSpan.FromSeconds(1),
                "setup, then ten frames of the exposure plus the time to save each");
            run.Ended.Should().Contain("all its frames are taken");
            p.Imaging.Should().Be(run.End - run.Start);
            p.Idle.Should().Be(p.Dark - p.Imaging);
            p.Notes.Should().BeEmpty();
        }

        [Test]
        public void The_preview_does_not_change_the_real_progress() {
            var t = Circumpolar("Polar", 10);
            t.Exposures[0].Done = 4;
            var p = Build(t);

            p.Runs[0].Frames.Should().Be(6, "only the frames not yet taken");
            t.Exposures[0].Done.Should().Be(4);
        }

        [Test]
        public void A_target_with_a_time_limit_hands_over_to_the_next_one() {
            var first = Circumpolar("First", 200);
            first.End = TestData.At(22, 0);
            var second = Circumpolar("Second", 5);
            var p = Build(first, second);

            p.Runs.Select(r => r.Target).Should().Equal(first, second);
            p.Runs[0].End.Should().BeOnOrBefore(TestData.Night(22), "its window closes at 22:00");
            p.Runs[0].Ended.Should().Contain("window closes");
            p.Runs[1].Start.Should().Be(p.Runs[0].End, "the next target follows at once");
            p.Notes.Should().Contain(n => n.Target.Id == first.Id && n.Text.Contains("frames") && n.Text.Contains("left after tonight"));
        }

        [Test]
        public void A_target_that_opens_later_is_waited_for_when_nothing_else_can_run() {
            var late = Circumpolar("Late", 5);
            late.Start = TestData.At(23, 0);
            var early = Circumpolar("Early", 30);
            var p = Build(late, early);

            p.Runs.Select(r => r.Target).Should().Equal(early, late);
            p.Waits.Should().ContainSingle(w => w.Next.Id == late.Id);
            p.Runs[1].Start.Should().BeCloseTo(TestData.Night(23), TimeSpan.FromMinutes(1), "Late starts when its time comes");
        }

        [Test]
        public void A_target_that_never_rises_is_left_out_with_the_reason() {
            var south = Circumpolar("South", 10);
            south.DecDegrees = -80;
            var p = Build(south);

            p.Runs.Should().BeEmpty();
            p.Rows.Should().ContainSingle().Which.Open.Should().BeEmpty();
            p.Notes.Should().ContainSingle().Which.Text.Should().Contain("not imaged").And.Contain("below the horizon");
        }

        [Test]
        public void Targets_not_ticked_and_complete_targets_are_not_planned() {
            var off = Circumpolar("Off", 10);
            off.Enabled = false;
            var done = Circumpolar("Done", 10);
            done.Exposures[0].Done = 10;
            var p = Build(off, done, Circumpolar("On", 5));

            p.Runs.Should().ContainSingle().Which.Target.Name.Should().Be("On");
            p.Rows.Select(r => r.Target.Name).Should().Equal("Done", "On");
            p.Rows.Select(r => r.Number).Should().Equal(2, 3);
        }

        [Test]
        public void It_follows_the_same_rule_as_the_planner_for_which_target_is_first() {
            var a = Circumpolar("A", 8);
            var b = Circumpolar("B", 8);
            var p = Build(a, b);

            // the list order is the priority: the planner finishes A before it takes B
            var selector = TestData.Selector();
            selector.Decide(new[] { a, b }, p.Runs[0].Start).Target.Should().BeSameAs(a);
            p.Runs.Select(r => r.Target).Should().Equal(a, b);
        }

        [Test]
        public void From_now_starts_the_preview_at_the_current_time() {
            var t = Circumpolar("Polar", 400);
            var now = TestData.Night(23);
            var p = NightPreview.Build(new[] { t }, TestData.Selector(), NightPlan.For(TestData.Site, now, TestData.Utc), now);

            p.FromNow.Should().BeTrue();
            p.Runs[0].Start.Should().Be(now);
        }
    }
}
