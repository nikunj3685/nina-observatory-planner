using NINA.ObservatoryPlanner.Core;
using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace NINA.ObservatoryPlanner.UI {

    /// <summary>
    /// The Night preview timeline: one row per ticked target, the hours it is open tonight (pale bar) and the hours the preview images it
    /// (solid bar), with dusk, dawn and now marked. Drawn like the Planning tools chart; the text colour follows the panel's theme.
    /// </summary>
    public sealed class NightTimeline : FrameworkElement {
        private const double LabelWidth = 124, PadRight = 8, RowHeight = 24, BarHeight = 14, AxisHeight = 28, TopPad = 4;
        private static readonly Typeface Mono = new("Consolas");
        private static readonly Color[] Palette = {
            Color.FromRgb(0xE3, 0xA6, 0x46), Color.FromRgb(0x6A, 0xA7, 0xD8), Color.FromRgb(0x57, 0xB9, 0x7C),
            Color.FromRgb(0xB3, 0x8B, 0xE0), Color.FromRgb(0xE0, 0x64, 0x5C), Color.FromRgb(0x4F, 0xC1, 0xC1)
        };

        public static readonly DependencyProperty PreviewProperty = DependencyProperty.Register(nameof(Preview), typeof(NightPreview), typeof(NightTimeline),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>The text colour: set from the theme in XAML (a plain element does not inherit it, and would draw black text).</summary>
        public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(NightTimeline),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

        public NightPreview Preview { get => (NightPreview)GetValue(PreviewProperty); set => SetValue(PreviewProperty, value); }

        public NightTimeline() {
            ClipToBounds = true;
            ToolTipService.SetInitialShowDelay(this, 200);
        }

        public static Color ColorOf(int index) => Palette[((index % Palette.Length) + Palette.Length) % Palette.Length];

        protected override Size MeasureOverride(Size available) {
            var rows = Preview?.Rows.Count ?? 0;
            return new Size(double.IsInfinity(available.Width) ? 400 : available.Width, TopPad + Math.Max(1, rows) * RowHeight + AxisHeight);
        }

        private double X(DateTime t) {
            var p = Preview;
            var width = ActualWidth - LabelWidth - PadRight;
            return LabelWidth + (t - p.From).TotalMinutes / Math.Max(1, (p.To - p.From).TotalMinutes) * width;
        }

        private double Clamp(double x) => Math.Max(LabelWidth, Math.Min(ActualWidth - PadRight, x));

        protected override void OnMouseMove(MouseEventArgs e) {
            var p = Preview;
            ToolTip = null;
            if (p == null) { return; }
            var pos = e.GetPosition(this);
            var index = (int)((pos.Y - TopPad) / RowHeight);
            if (index < 0 || index >= p.Rows.Count) { return; }
            var row = p.Rows[index];
            foreach (var r in row.Runs) {
                if (pos.X >= X(r.Start) && pos.X <= X(r.End)) {
                    ToolTip = $"{row.Target.Name}\n{r.Start:HH:mm} to {r.End:HH:mm} · {NightPreview.Duration(r.End - r.Start)} · {r.Frames} frames\n{r.Why}\n{r.Ended}";
                    return;
                }
            }
            foreach (var o in row.Open) {
                if (pos.X >= X(o.From) && pos.X <= X(o.To)) {
                    ToolTip = $"{row.Target.Name}\nOpen {o.From:HH:mm} to {o.To:HH:mm}; not imaged in this part of the night";
                    return;
                }
            }
        }

        protected override void OnRender(DrawingContext dc) {
            var p = Preview;
            var w = ActualWidth;
            var h = ActualHeight;
            if (p == null || w <= LabelWidth + PadRight + 20) { return; }
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var ink = Foreground ?? Brushes.White;
            var faint = new SolidColorBrush(Color.FromArgb(0x38, 0x80, 0x88, 0x92));
            var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x88, 0x92)), 1) { DashStyle = new DashStyle(new double[] { 2, 3 }, 0) };
            double top = TopPad, bottom = TopPad + Math.Max(1, p.Rows.Count) * RowHeight;
            double x0 = LabelWidth, x1 = w - PadRight;

            // daylight and twilight are dimmer than the dark hours
            {
                DateTime dusk = p.DarkFrom, dawn = p.DarkTo;
                var dim = new SolidColorBrush(Color.FromArgb(0x30, 0x80, 0x88, 0x92));
                dc.DrawRectangle(dim, null, new Rect(new Point(x0, top), new Point(Clamp(X(dusk)), bottom)));
                dc.DrawRectangle(dim, null, new Rect(new Point(Clamp(X(dawn)), top), new Point(x1, bottom)));
            }

            // hours
            var step = w < 560 ? 2 : 1;
            var first = new DateTime(p.From.Year, p.From.Month, p.From.Day, p.From.Hour, 0, 0).AddHours(1);
            var i = 0;
            for (var hour = first; hour < p.To; hour = hour.AddHours(1), i++) {
                var x = X(hour);
                dc.DrawLine(gridPen, new Point(x, top), new Point(x, bottom));
                if (i % step == 0) { Text(dc, hour.ToString("HH:mm", CultureInfo.InvariantCulture), x, bottom + 6, ink, 11, TextAlignment.Center, dpi, 1, w); }
            }

            if (p.Rows.Count == 0) {
                Text(dc, p.HasTargets ? "Nothing to image" : "Tick a target with exposures to see the night.", x0 + 8, top + 4, ink, 12, TextAlignment.Left, dpi, 0.7, x1 - x0);
            }

            for (var r = 0; r < p.Rows.Count; r++) {
                var row = p.Rows[r];
                var y = top + r * RowHeight;
                var color = ColorOf(row.Number - 1);
                var solid = new SolidColorBrush(color);
                var pale = new SolidColorBrush(Color.FromArgb(0x4A, color.R, color.G, color.B));
                Text(dc, $"{row.Number} {row.Target.Name}", 2, y + 4, ink, 12, TextAlignment.Left, dpi, row.Target.IsComplete ? 0.45 : 1, LabelWidth - 8);
                dc.DrawLine(new Pen(faint, 1), new Point(x0, y + RowHeight), new Point(x1, y + RowHeight));
                var by = y + (RowHeight - BarHeight) / 2;
                foreach (var o in row.Open) {
                    var a = Clamp(X(o.From));
                    var b = Clamp(X(o.To));
                    if (b > a) { dc.DrawRoundedRectangle(pale, null, new Rect(a, by, b - a, BarHeight), 3, 3); }
                }
                foreach (var run in row.Runs) {
                    var a = Clamp(X(run.Start));
                    var b = Clamp(X(run.End));
                    if (b - a < 2) { b = a + 2; }
                    dc.DrawRoundedRectangle(solid, null, new Rect(a, by, b - a, BarHeight), 3, 3);
                    if (b - a > 78) {
                        Text(dc, $"{run.Start:HH:mm} to {run.End:HH:mm}", a + 4, by - 0.5, Brushes.Black, 10.5, TextAlignment.Left, dpi, 0.9, b - a - 6);
                    }
                }
            }

            // dusk / dawn / now
            Marker(dc, p.DarkFrom, "dusk", top, bottom, ink, dpi);
            Marker(dc, p.DarkTo, "dawn", top, bottom, ink, dpi);
            if (p.FromNow && p.Night.Now >= p.From && p.Night.Now <= p.To) {
                var x = X(p.Night.Now);
                dc.DrawLine(new Pen(PlannerBrushes.Unsafe, 1.5) { DashStyle = new DashStyle(new double[] { 4, 3 }, 0) }, new Point(x, top), new Point(x, bottom));
            }
        }

        private void Marker(DrawingContext dc, DateTime? at, string label, double top, double bottom, Brush ink, double dpi) {
            if (at is not DateTime t || t < Preview.From || t > Preview.To) { return; }
            var x = X(t);
            dc.DrawLine(new Pen(PlannerBrushes.Muted, 1.2), new Point(x, top), new Point(x, bottom));
        }

        private static void Text(DrawingContext dc, string text, double x, double y, Brush brush, double size, TextAlignment align, double dpi, double opacity, double maxWidth) {
            var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Mono, size, brush, dpi) {
                TextAlignment = align, MaxTextWidth = Math.Max(10, maxWidth), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis
            };
            if (opacity < 1) { dc.PushOpacity(opacity); }
            dc.DrawText(ft, new Point(align == TextAlignment.Center ? x - ft.MaxTextWidth / 2 : x, y));
            if (opacity < 1) { dc.Pop(); }
        }
    }
}
