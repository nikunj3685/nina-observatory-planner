using FluentAssertions;
using NINA.ObservatoryPlanner.UI;
using NUnit.Framework;
using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NINA.ObservatoryPlanner.Tests {

    [TestFixture, Apartment(ApartmentState.STA), NonParallelizable]
    public class PlannerIconTests {
        [Test]
        public void The_toolbar_icon_is_a_frozen_shape_inside_the_logo_square() {
            var icon = PlannerIcon.Create();
            icon.IsFrozen.Should().BeTrue();
            var bounds = icon.Bounds;
            bounds.Left.Should().BeGreaterThan(90);
            bounds.Right.Should().BeLessThan(430);
            bounds.Top.Should().BeGreaterThan(90);
            bounds.Bottom.Should().BeLessThan(460);
        }

        [Test, Explicit("Saves a picture of the toolbar icon, white and grey, for a person to look at")]
        public void Render_the_toolbar_icon() {
            var folder = Environment.GetEnvironmentVariable("OP_RENDER_DIR") ?? Path.Combine(Path.GetTempPath(), "op-render");
            Directory.CreateDirectory(folder);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x1b, 0x1b, 0x1b)), null, new Rect(0, 0, 360, 120));
                int x = 10;
                foreach (var (size, color) in new[] { (96, Colors.White), (96, Color.FromRgb(0x9a, 0x9a, 0x9a)), (32, Colors.White), (32, Color.FromRgb(0x9a, 0x9a, 0x9a)) }) {
                    var icon = PlannerIcon.Create();
                    var b = icon.Bounds;
                    double scale = size / Math.Max(b.Width, b.Height);
                    dc.PushTransform(new TranslateTransform(x, 10));
                    dc.PushTransform(new ScaleTransform(scale, scale));
                    dc.PushTransform(new TranslateTransform(-b.Left, -b.Top));
                    dc.DrawGeometry(new SolidColorBrush(color), null, icon);
                    dc.Pop(); dc.Pop(); dc.Pop();
                    x += size + 20;
                }
            }
            var bitmap = new RenderTargetBitmap(360, 120, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(folder, "toolbar-icon.png"));
            encoder.Save(file);
        }
    }
}
