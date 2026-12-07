using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AkvrLauncher
{
    /// <summary>A plate with the top-left and bottom-right corners cut off (the HUD look). Hosts one child.</summary>
    public class Chamfer : Decorator
    {
        public static readonly DependencyProperty FillProperty = DependencyProperty.Register("Fill", typeof(Brush), typeof(Chamfer),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register("Stroke", typeof(Brush), typeof(Chamfer),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register("StrokeThickness", typeof(double), typeof(Chamfer),
            new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty CutProperty = DependencyProperty.Register("Cut", typeof(double), typeof(Chamfer),
            new FrameworkPropertyMetadata(7.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public Brush Fill { get => (Brush)GetValue(FillProperty); set => SetValue(FillProperty, value); }
        public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
        public double StrokeThickness { get => (double)GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }
        public double Cut { get => (double)GetValue(CutProperty); set => SetValue(CutProperty, value); }

        public static Geometry Shape(Size s, double cut, double inset)
        {
            double w = s.Width, h = s.Height, c = Math.Min(cut, Math.Min(w, h) / 2);
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(inset + c, inset), true, true);
                ctx.LineTo(new Point(w - inset, inset), true, false);
                ctx.LineTo(new Point(w - inset, h - inset - c), true, false);
                ctx.LineTo(new Point(w - inset - c, h - inset), true, false);
                ctx.LineTo(new Point(inset, h - inset), true, false);
                ctx.LineTo(new Point(inset, inset + c), true, false);
            }
            g.Freeze();
            return g;
        }

        protected override void OnRender(DrawingContext dc)
        {
            double t = StrokeThickness;
            var pen = Stroke != null && t > 0 ? new Pen(Stroke, t) : null;
            dc.DrawGeometry(Fill, pen, Shape(RenderSize, Cut, pen != null ? t / 2 : 0));
        }
    }

    /// <summary>A panel framed by thin HUD corner brackets, with an optional caption in the top line.</summary>
    public class HudFrame : Decorator
    {
        public string Caption { get; set; }
        public Brush Fill { get; set; } = Theme.B(Theme.Panel, 0.82);
        public Brush LineBrush { get; set; } = Theme.B(Theme.Line);
        public Brush CornerBrush { get; set; } = Theme.B(Theme.Accent, 0.85);
        public Thickness Inner { get; set; } = new Thickness(18, 34, 18, 16);

        public HudFrame() { SnapsToDevicePixels = true; }

        protected override Size MeasureOverride(Size c)
        {
            var inner = new Size(Math.Max(0, c.Width - Inner.Left - Inner.Right), Math.Max(0, c.Height - Inner.Top - Inner.Bottom));
            if (Child == null) return new Size(Inner.Left + Inner.Right, Inner.Top + Inner.Bottom);
            Child.Measure(inner);
            return new Size(Child.DesiredSize.Width + Inner.Left + Inner.Right, Child.DesiredSize.Height + Inner.Top + Inner.Bottom);
        }

        protected override Size ArrangeOverride(Size s)
        {
            Child?.Arrange(new Rect(Inner.Left, Inner.Top, Math.Max(0, s.Width - Inner.Left - Inner.Right), Math.Max(0, s.Height - Inner.Top - Inner.Bottom)));
            return s;
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            dc.DrawGeometry(Fill, new Pen(LineBrush, 1), Chamfer.Shape(RenderSize, 12, 0.5));
            var p = new Pen(CornerBrush, 2);
            double L = 16;
            // top-left (follows the cut) and bottom-right brackets
            dc.DrawLine(p, new Point(0.5, 12 + L), new Point(0.5, 12));
            dc.DrawLine(p, new Point(0.5, 12), new Point(12, 0.5));
            dc.DrawLine(p, new Point(12, 0.5), new Point(12 + L, 0.5));
            dc.DrawLine(p, new Point(w - 0.5, h - 12 - L), new Point(w - 0.5, h - 12));
            dc.DrawLine(p, new Point(w - 0.5, h - 12), new Point(w - 12, h - 0.5));
            dc.DrawLine(p, new Point(w - 12, h - 0.5), new Point(w - 12 - L, h - 0.5));
            // small ticks on the other two corners
            var thin = new Pen(Theme.B(Theme.LineHi), 1);
            dc.DrawLine(thin, new Point(w - 10, 0.5), new Point(w - 0.5, 0.5));
            dc.DrawLine(thin, new Point(w - 0.5, 0.5), new Point(w - 0.5, 10));
            dc.DrawLine(thin, new Point(0.5, h - 10), new Point(0.5, h - 0.5));
            dc.DrawLine(thin, new Point(0.5, h - 0.5), new Point(10, h - 0.5));
            if (!string.IsNullOrEmpty(Caption))
            {
                var ft = SpacedText.Format(Caption.ToUpperInvariant(), 11, FontWeights.SemiBold, Theme.B(Theme.TextDim), this);
                double x = Inner.Left, sp = 2.2;
                foreach (var f in ft) { dc.DrawText(f, new Point(x, 12)); x += f.WidthIncludingTrailingWhitespace + sp; }
                dc.DrawLine(new Pen(Theme.B(Theme.Accent), 2), new Point(Inner.Left, 28), new Point(Inner.Left + 22, 28));
                dc.DrawLine(new Pen(Theme.B(Theme.Line), 1), new Point(Inner.Left + 26, 28.5), new Point(w - Inner.Right, 28.5));
            }
        }
    }

    /// <summary>Text with letter spacing (WPF has none): titles and captions.</summary>
    public class SpacedText : FrameworkElement
    {
        public string Text { get; set; } = "";
        public double Size { get; set; } = 14;
        public double Spacing { get; set; } = 2;
        public FontWeight Weight { get; set; } = FontWeights.SemiBold;
        public Brush Foreground { get; set; } = Theme.B(Theme.Text);

        public static FormattedText[] Format(string s, double size, FontWeight w, Brush b, Visual v)
        {
            var tf = new Typeface(Theme.Display, FontStyles.Normal, w, FontStretches.Normal);
            double dpi = 1.0;
            try { dpi = VisualTreeHelper.GetDpi(v).PixelsPerDip; } catch { }
            var arr = new FormattedText[s.Length];
            for (int i = 0; i < s.Length; i++)
                arr[i] = new FormattedText(s[i].ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, size, b, dpi);
            return arr;
        }

        protected override Size MeasureOverride(Size c)
        {
            var f = Format(Text, Size, Weight, Foreground, this);
            double w = 0, h = 0;
            foreach (var x in f) { w += x.WidthIncludingTrailingWhitespace + Spacing; h = Math.Max(h, x.Height); }
            return new Size(Math.Max(0, w - Spacing), h);
        }

        protected override void OnRender(DrawingContext dc)
        {
            double x = 0;
            foreach (var f in Format(Text, Size, Weight, Foreground, this)) { dc.DrawText(f, new Point(x, 0)); x += f.WidthIncludingTrailingWhitespace + Spacing; }
        }
    }

    /// <summary>The launcher's mark: an angular visor/cowl shape (original art).</summary>
    public class Emblem : FrameworkElement
    {
        public Brush Fill { get; set; } = Theme.B(Theme.Accent);

        public static Geometry Shape(double s)
        {
            // A cowl-like chevron: two pointed ears and a visor slit. Unit square scaled to s.
            var g = Geometry.Parse("M 0.08,0.22 L 0.24,0.04 L 0.34,0.30 L 0.66,0.30 L 0.76,0.04 L 0.92,0.22 L 0.92,0.62 L 0.50,0.96 L 0.08,0.62 Z " +
                                   "M 0.22,0.48 L 0.44,0.56 L 0.44,0.62 L 0.24,0.58 Z M 0.78,0.48 L 0.56,0.56 L 0.56,0.62 L 0.76,0.58 Z").Clone();
            g.Transform = new ScaleTransform(s, s);
            g.Freeze();
            return g;
        }

        protected override Size MeasureOverride(Size c) => new Size(Width > 0 ? Width : 32, Height > 0 ? Height : 32);

        protected override void OnRender(DrawingContext dc)
        {
            // The eye slits are holes: path mini-language geometry fills even-odd.
            dc.DrawGeometry(Fill, null, Shape(Math.Min(ActualWidth, ActualHeight)));
        }
    }

    /// <summary>Small factories so the pages read like a layout, not like plumbing.</summary>
    internal static class Ui
    {
        public static TextBlock Text(string s, double size = 13, Brush fg = null, FontWeight? weight = null, bool display = false, TextWrapping wrap = TextWrapping.Wrap)
            => new TextBlock
            {
                Text = s,
                FontSize = size,
                Foreground = fg ?? Theme.B(Theme.Text),
                FontWeight = weight ?? FontWeights.Normal,
                FontFamily = display ? Theme.Display : Theme.Body,
                TextWrapping = wrap,
                TextTrimming = wrap == TextWrapping.NoWrap ? TextTrimming.CharacterEllipsis : TextTrimming.None,
            };

        public static TextBlock Dim(string s, double size = 12) => Text(s, size, Theme.B(Theme.TextDim));

        public static Button Button(string label, RoutedEventHandler click, string style = "HudButton", string tip = null)
        {
            var b = new Button { Content = label, Style = Theme.Style(style) };
            if (click != null) b.Click += click;
            if (tip != null) b.ToolTip = tip;
            return b;
        }

        public static CheckBox Switch(string title, string detail, bool on, Action<bool> changed)
        {
            var sp = new StackPanel();
            sp.Children.Add(Text(title, 13.5, null, FontWeights.SemiBold));
            if (!string.IsNullOrEmpty(detail)) { var d = Dim(detail); d.Margin = new Thickness(0, 2, 0, 0); sp.Children.Add(d); }
            var cb = new CheckBox { Style = Theme.Style("Switch"), Content = sp, IsChecked = on, Margin = new Thickness(0, 0, 0, 14) };
            cb.Checked += (s, e) => changed?.Invoke(true);
            cb.Unchecked += (s, e) => changed?.Invoke(false);
            return cb;
        }

        public static WrapPanel Choices(string[] labels, int selected, Action<int> picked, string group)
        {
            var wp = new WrapPanel();
            for (int i = 0; i < labels.Length; i++)
            {
                int idx = i;
                var rb = new RadioButton { Content = labels[i], GroupName = group, Style = Theme.Style("Choice"), IsChecked = i == selected };
                rb.Checked += (s, e) => picked?.Invoke(idx);
                wp.Children.Add(rb);
            }
            return wp;
        }

        public static FrameworkElement Section(string title, string note = null)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 4, 0, 10) };
            sp.Children.Add(new SpacedText { Text = title.ToUpperInvariant(), Size = 12, Spacing = 2.4, Foreground = Theme.B(Theme.Accent) });
            if (note != null) { var n = Dim(note); n.Margin = new Thickness(0, 4, 0, 0); sp.Children.Add(n); }
            return sp;
        }

        public static Border Rule(double top = 6, double bottom = 14) => new Border { Height = 1, Background = Theme.B(Theme.Line), Margin = new Thickness(0, top, 0, bottom) };

        public static Ellipse Dot(CheckState s, double size = 10)
        {
            var e = new Ellipse { Width = size, Height = size, Fill = Theme.StateBrush(s), VerticalAlignment = VerticalAlignment.Center };
            if (s == CheckState.Info) { e.Fill = Brushes.Transparent; e.Stroke = Theme.StateBrush(s); e.StrokeThickness = 1.5; }
            return e;
        }

        public static ScrollViewer Scroll(UIElement content) => new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 8, 0),
        };
    }
}
