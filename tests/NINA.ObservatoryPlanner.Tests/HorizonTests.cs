using FluentAssertions;
using NINA.ObservatoryPlanner.Core;
using NINA.ObservatoryPlanner.UI.Dialogs;
using NUnit.Framework;
using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NINA.ObservatoryPlanner.Tests {

    [TestFixture]
    public class AzimuthTests {
        private static readonly Site Home = new(45.0, -74.0);
        private static readonly DateTime Utc = new(2026, 11, 20, 3, 0, 0, DateTimeKind.Utc);

        /// <summary>RA (hours) that is on the meridian at <see cref="Utc"/>, shifted by <paramref name="hourAngleDeg"/> (west positive).</summary>
        private static double RaAt(double hourAngleDeg) => (Sky.GmstDegrees(Utc) + Home.LongitudeDeg - hourAngleDeg + 720) % 360 / 15.0;

        [Test]
        public void An_object_on_the_meridian_south_of_the_zenith_is_due_south() {
            Sky.Azimuth(RaAt(0), 0, Home, Utc).Should().BeApproximately(180, 0.01);
            Sky.Altitude(RaAt(0), 0, Home, Utc).Should().BeApproximately(45, 0.01);
        }

        [Test]
        public void An_object_on_the_meridian_north_of_the_zenith_is_due_north() {
            var az = Sky.Azimuth(RaAt(0), 60, Home, Utc);
            Math.Min(az, 360 - az).Should().BeLessThan(0.01);
        }

        [Test]
        public void A_target_moves_from_east_through_south_to_west() {
            Sky.Azimuth(RaAt(-45), 0, Home, Utc).Should().BeInRange(90, 180, "before the meridian it is in the south-east");
            Sky.Azimuth(RaAt(45), 0, Home, Utc).Should().BeInRange(180, 270, "after the meridian it is in the south-west");
        }

        [Test]
        public void A_rising_equatorial_object_comes_up_in_the_east() {
            // 6 hours before the meridian an object on the celestial equator is on the horizon, due east
            Sky.Azimuth(RaAt(-90), 0, Home, Utc).Should().BeApproximately(90, 0.5);
            Sky.Altitude(RaAt(-90), 0, Home, Utc).Should().BeApproximately(0, 0.5);
        }
    }

    /// <summary>Saves a picture of the chart with a made-up custom horizon. Run it by hand (OP_RENDER_DIR).</summary>
    [TestFixture, Apartment(ApartmentState.STA), NonParallelizable, Explicit("Saves a picture of the planning chart for a person to look at")]
    public class HorizonChartRenderTests {
        /// <summary>A target that rises in the east and sets in the west tonight, so it passes through every part of the horizon.</summary>
        private static PlannerTarget Crossing() {
            var t = TestData.Circumpolar("Orion Nebula", frames: 10, exposure: 300);
            t.RaHours = 5.6; t.DecDegrees = -5.4;
            return t;
        }

        [Test]
        public void Render_the_planning_chart_with_a_custom_horizon() {
            var folder = Environment.GetEnvironmentVariable("OP_RENDER_DIR") ?? Path.Combine(Path.GetTempPath(), "op-render");
            Directory.CreateDirectory(folder);
            var site = new Site(45.38, -74.11);
            var night = NightPlan.For(site, new DateTime(2026, 11, 20, 12, 0, 0), l => l.ToUniversalTime());
            var chart = new AltitudeChart {
                Night = night, Target = Crossing(), Width = 860, Height = 500,
                // trees to the east (up to 35°), a house in the south-west (25°), low elsewhere
                CustomHorizon = az => az is > 60 and < 120 ? 35 : az is > 200 and < 250 ? 25 : 8
            };
            chart.Measure(new Size(860, 500));
            chart.Arrange(new Rect(0, 0, 860, 500));
            chart.UpdateLayout();
            var bitmap = new RenderTargetBitmap(860, 500, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(chart);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(folder, "planning-chart-custom-horizon.png"));
            encoder.Save(file);
        }
    }
}
