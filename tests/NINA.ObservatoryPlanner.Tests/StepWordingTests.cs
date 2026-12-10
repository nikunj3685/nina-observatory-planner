using FluentAssertions;
using NINA.ObservatoryPlanner.Core;
using NUnit.Framework;

namespace NINA.ObservatoryPlanner.Tests {
    [TestFixture]
    public class StepWordingTests {
        [Test]
        public void Known_instructions_say_what_the_planner_is_doing() {
            StepWording.Describe("SlewScopeToRaDec", "Slew to RA/Dec", "M 33").Should().Be("Slewing to M 33");
            StepWording.Describe("CoolCamera", "Cool Camera").Should().Be("Cooling the camera");
            StepWording.Describe("ParkScope", "Park Scope").Should().Be("Parking the mount");
        }

        [Test]
        public void An_unknown_instruction_shows_its_own_name() {
            StepWording.Describe("SomePluginThing", "My Plugin Step").Should().Be("My Plugin Step");
            StepWording.Describe("SomePluginThing", "").Should().Be("Running an instruction");
        }

        [Test]
        public void The_imaging_line_names_target_filter_length_and_exposure_number() {
            StepWording.Imaging("443 Panel 1", "OIII ", 300, 76, 200).Should().Be("443 Panel 1: OIII 300 s, exposure 76 of 200");
        }
    }
}
