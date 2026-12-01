using FluentAssertions;
using NUnit.Framework;
using System.IO;
using System.Text.RegularExpressions;

namespace NINA.ObservatoryPlanner.Tests {

    /// <summary>Keeps the release documents in step with the plugin version (see PUBLISHING.md, "Each release").</summary>
    [TestFixture]
    public class DocsConsistencyTests {

        private static string RepoRoot() {
            var d = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
            while (d != null && !File.Exists(Path.Combine(d.FullName, "NINA.ObservatoryPlanner.slnx"))) { d = d.Parent; }
            return d?.FullName ?? throw new DirectoryNotFoundException("repository root");
        }

        private static string Version() {
            var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", "NINA.ObservatoryPlanner", "NINA.ObservatoryPlanner.csproj"));
            return Regex.Match(csproj, @"<Version>([\d.]+)</Version>").Groups[1].Value;
        }

        [Test]
        public void The_changelog_starts_with_a_section_for_the_plugin_version() {
            var changelog = File.ReadAllText(Path.Combine(RepoRoot(), "CHANGELOG.md"));
            var first = Regex.Match(changelog, @"^## ([\d.]+)", RegexOptions.Multiline).Groups[1].Value;
            Version().Should().NotBeEmpty();
            first.Should().Be(Version(), "every version change needs a CHANGELOG entry, and the newest entry is the current version");
        }

        [Test]
        public void The_in_app_Info_guide_has_a_section_for_every_main_part_of_the_panel() {
            var xaml = File.ReadAllText(Path.Combine(RepoRoot(), "src", "NINA.ObservatoryPlanner", "UI", "PlannerView.xaml"));
            foreach (var heading in new[] { "GETTING STARTED", "TARGET SETTINGS", "SEQUENCE TAB: THE FOUR STAGES", "WEATHER AND THE NIGHT", "PAUSE AND START SEQUENCE", "RESTARTS, FILES AND LOGS", "SUPPORT" }) {
                xaml.Should().Contain($"Text=\"{heading}\"", "the Info guide must keep a section for it; update it when the feature changes");
            }
        }
    }
}
