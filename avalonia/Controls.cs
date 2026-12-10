// Графика рисуется вручную через DrawingContext: так она одинаково выглядит
// на любом масштабе экрана и не тянет за собой чартовые библиотеки.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;

namespace WtfNetWatch.Ui
{
    static class Palette
    {
        static readonly Dictionary<(ThemeVariant, string), Color> colors = new();

        static Color FromTheme(string key, uint fallback)
        {
            var app = Application.Current;
            var variant = app?.ActualThemeVariant ?? ThemeVariant.Dark;
            if (colors.TryGetValue((variant, key), out var color)) return color;
            if (app != null && app.TryGetResource(key, variant, out var value) && value is ISolidColorBrush brush)
                return colors[(variant, key)] = brush.Color;
            return Color.FromUInt32(0xFF000000 | fallback);
        }

        public static Color Bg => FromTheme(nameof(Bg), 0x0B0E13);
        public static Color Surface => FromTheme(nameof(Surface), 0x12161D);
        public static Color PanelInset => FromTheme(nameof(PanelInset), 0x0E131A);
        public static Color Line => FromTheme(nameof(Line), 0x1E2531);
        public static Color Text => FromTheme(nameof(Text), 0xDDE3EA);
        public static Color Muted => FromTheme(nameof(Muted), 0x8D99A9);
        public static Color Faint => FromTheme(nameof(Faint), 0x778598);
        public static Color Accent => FromTheme(nameof(Accent), 0x4C8DFF);
        public static Color Ok => FromTheme(nameof(Ok), 0x34D399);
        public static Color Warn => FromTheme(nameof(Warn), 0xFBBF24);
        public static Color Part => FromTheme(nameof(Part), 0xFB923C);
        public static Color Bad => FromTheme(nameof(Bad), 0xF87171);
        public static Color BadDeep => FromTheme(nameof(BadDeep), 0xDC2626);
        public static Color Purple => FromTheme(nameof(Purple), 0xA78BFA);

        public static Color Sev(int s)
        {
            if (s <= 0) return Ok;
            if (s == 1) return Warn;
            if (s == 2) return Part;
            return BadDeep;
        }
        public static IBrush B(Color c) => new SolidColorBrush(c);
        public static IBrush B(Color c, double opacity) => new SolidColorBrush(c, opacity);
    }

    class Ser
    {
        public string Name;
        public Color Color;
        public List<double?> Values = new();
        public bool Fill;
        public Ser(string n, Color c, bool fill = false) { Name = n; Color = c; Fill = fill; }
    }

    // ── Линейный график: сетка, подписи, несколько серий, подсказка под курсором
    class Chart : Control
    {
        public List<Ser> Series = new();
        public List<string> Labels = new();
        public string Unit = "";
        public double? FixedMax;
        public bool BinarySeries;

        int hover = -1;
        static readonly Typeface Face = new Typeface("Segoe UI");

        public Chart() { ClipToBounds = false; }

        public void Update(List<Ser> series, List<string> labels)
        {
            Series = series ?? new List<Ser>();
            Labels = labels ?? new List<string>();
            InvalidateVisual();
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            var p = e.GetPosition(this);
            int n = Series.Count > 0 ? Series.Max(s => s.Values.Count) : 0;
            var plot = Plot();
            if (n < 2 || !plot.Contains(p)) { if (hover != -1) { hover = -1; InvalidateVisual(); } return; }
            int i = (int)Math.Round((p.X - plot.X) / plot.Width * (n - 1));
            i = Math.Max(0, Math.Min(n - 1, i));
            if (i != hover) { hover = i; InvalidateVisual(); }
        }
        protected override void OnPointerExited(PointerEventArgs e)
        {
            if (hover != -1) { hover = -1; InvalidateVisual(); }
        }

        Rect Plot() => new Rect(38, 8, Math.Max(10, Bounds.Width - 48), Math.Max(10, Bounds.Height - 30));

        public override void Render(DrawingContext g)
        {
            var plot = Plot();
            int n = Series.Count > 0 ? Series.Max(s => s.Values.Count) : 0;

            if (n < 2)
            {
                Txt(g, "данных пока мало", plot.X + 4, plot.Y + plot.Height / 2 - 8, Palette.Faint, 11.5);
                return;
            }

            double max = FixedMax ?? 1;
            if (!FixedMax.HasValue)
                foreach (var s in Series) foreach (var v in s.Values) if (v.HasValue && v.Value > max) max = v.Value;
            max = Nice(max);

            var gridPen = new Pen(Palette.B(Palette.Line), 1);
            int gridIntervals = BinarySeries ? 1 : 4;
            for (int i = 0; i <= gridIntervals; i++)
            {
                double y = plot.Bottom - plot.Height * i / gridIntervals;
                g.DrawLine(gridPen, new Point(plot.X, y), new Point(plot.Right, y));
                Txt(g, FmtY(max * i / gridIntervals), 2, y - 7, Palette.Faint, 10);
            }

            foreach (var s in Series)
            {
                if (s.Values.Count < 2) continue;
                var pts = new List<Point>();
                var segs = new List<List<Point>>();
                for (int i = 0; i < s.Values.Count; i++)
                {
                    if (!s.Values[i].HasValue)
                    {
                        if (pts.Count > 1) segs.Add(pts);
                        pts = new List<Point>();
                        continue;
                    }
                    double x = plot.X + plot.Width * i / (s.Values.Count - 1.0);
                    double y = plot.Bottom - plot.Height * Math.Min(s.Values[i].Value, max) / max;
                    if (BinarySeries && pts.Count > 0) pts.Add(new Point(x, pts[^1].Y));
                    pts.Add(new Point(x, y));
                }
                if (pts.Count > 1) segs.Add(pts);

                foreach (var seg in segs)
                {
                    if (s.Fill)
                    {
                        var fill = new StreamGeometry();
                        using (var c = fill.Open())
                        {
                            c.BeginFigure(new Point(seg[0].X, plot.Bottom), true);
                            foreach (var pt in seg) c.LineTo(pt);
                            c.LineTo(new Point(seg[^1].X, plot.Bottom));
                            c.EndFigure(true);
                        }
                        g.DrawGeometry(Palette.B(s.Color, 0.13), null, fill);
                    }
                    var geo = new StreamGeometry();
                    using (var c = geo.Open())
                    {
                        c.BeginFigure(seg[0], false);
                        foreach (var pt in seg.Skip(1)) c.LineTo(pt);
                        c.EndFigure(false);
                    }
                    g.DrawGeometry(null, new Pen(Palette.B(s.Color), 1.8, lineJoin: PenLineJoin.Round), geo);
                }
            }

            if (Labels.Count >= 2)
            {
                Txt(g, Labels[0], plot.X, plot.Bottom + 5, Palette.Faint, 10);
                var t = Fmt(Labels[^1], 10, Palette.Faint);
                g.DrawText(t, new Point(plot.Right - t.Width, plot.Bottom + 5));
            }

            double lx = plot.X + 2;
            foreach (var s in Series)
            {
                g.DrawRectangle(Palette.B(s.Color), null, new Rect(lx, plot.Y + 1, 9, 9), 2, 2);
                var t = Fmt(s.Name, 10.5, Palette.Muted);
                g.DrawText(t, new Point(lx + 13, plot.Y - 2));
                lx += 13 + t.Width + 14;
            }

            if (hover >= 0 && hover < n)
            {
                double hx = plot.X + plot.Width * hover / (n - 1.0);
                g.DrawLine(new Pen(Palette.B(Palette.Text, 0.22), 1), new Point(hx, plot.Y), new Point(hx, plot.Bottom));

                var lines = new List<string>();
                if (hover < Labels.Count) lines.Add(Labels[hover]);
                foreach (var s in Series)
                {
                    if (hover >= s.Values.Count) continue;
                    var v = s.Values[hover];
                    lines.Add(s.Name + ": " + (v.HasValue ? FmtY(v.Value) : "—"));
                }
                double w = 0, h = 8;
                foreach (var l in lines) { var t = Fmt(l, 11, Palette.Text); w = Math.Max(w, t.Width); h += t.Height; }
                w += 18;
                double bx = hx + 12; if (bx + w > plot.Right) bx = hx - w - 12;
                bx = Math.Max(plot.X, bx);
                double by = plot.Y + 4;
                g.DrawRectangle(Palette.B(Palette.PanelInset, 0.96), new Pen(Palette.B(Palette.Line), 1),
                                new Rect(bx, by, w, h), 8, 8);
                double ty = by + 4;
                foreach (var l in lines) { var t = Fmt(l, 11, Palette.Text); g.DrawText(t, new Point(bx + 9, ty)); ty += t.Height; }

                foreach (var s in Series)
                {
                    if (hover >= s.Values.Count) continue;
                    var v = s.Values[hover];
                    if (!v.HasValue) continue;
                    double y = plot.Bottom - plot.Height * Math.Min(v.Value, max) / max;
                    g.DrawEllipse(Palette.B(s.Color), null, new Point(hx, y), 3.5, 3.5);
                }
            }
        }

        void Txt(DrawingContext g, string s, double x, double y, Color c, double size)
            => g.DrawText(Fmt(s, size, c), new Point(x, y));

        static FormattedText Fmt(string s, double size, Color c)
            => new FormattedText(s ?? "", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                                 Face, size, Palette.B(c));

        string FmtY(double v)
        {
            if (Unit == "%") return Math.Round(v) + "%";
            if (v >= 100) return Math.Round(v).ToString(CultureInfo.InvariantCulture);
            return Math.Round(v, 1).ToString("0.#", CultureInfo.InvariantCulture);
        }
        // Шаги подобраны частые: с грубой шкалой (1/2/5/10) значение 260 давало
        // потолок 500, и половина графика оставалась пустой.
        static readonly double[] Steps = { 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10 };
        static double Nice(double v)
        {
            if (v <= 0) return 1;
            double m = Math.Pow(10, Math.Floor(Math.Log10(v)));
            foreach (double s in Steps) if (v <= s * m) return s * m;
            return 10 * m;
        }
    }

    // ── Полоса пульса: одно деление = один такт
    class PulseBar : Control
    {
        public List<bool> Values = new();
        public void Update(List<bool> v) { Values = v ?? new List<bool>(); InvalidateVisual(); }

        public override void Render(DrawingContext g)
        {
            int n = Values.Count;
            if (n == 0) return;
            double w = Bounds.Width / n;
            var up = Palette.B(Palette.Ok);
            var down = Palette.B(Palette.BadDeep);
            for (int i = 0; i < n; i++)
            {
                double x = w * i;
                double bw = Math.Max(1, w - 1.2);
                if (Values[i])
                {
                    double h = Bounds.Height * 0.34;
                    g.DrawRectangle(up, null, new Rect(x, Bounds.Height - h, bw, h), 1.5, 1.5);
                }
                else
                {
                    g.DrawRectangle(down, null, new Rect(x, 0, bw, Bounds.Height), 1.5, 1.5);
                }
            }
        }
    }

    // ── Лента наблюдения: цвет = худший замер в отрезке
    class TimelineBar : Control
    {
        public List<int> Values = new();
        public void Update(List<int> v) { Values = v ?? new List<int>(); InvalidateVisual(); }

        public override void Render(DrawingContext g)
        {
            int n = Values.Count;
            if (n == 0) return;
            double w = Bounds.Width / n;
            for (int i = 0; i < n; i++)
            {
                var c = Values[i] < 0 ? Palette.Line : Palette.Sev(Values[i]);
                g.DrawRectangle(Palette.B(c), null, new Rect(w * i, 0, Math.Max(1, w), Bounds.Height));
            }
        }
    }

    // ── Спарклайн серьёзности замеров
    class Spark : Control
    {
        public List<int> Values = new();
        public void Update(List<int> v) { Values = v ?? new List<int>(); InvalidateVisual(); }

        public override void Render(DrawingContext g)
        {
            int n = Values.Count;
            if (n == 0) return;
            double w = Bounds.Width / n;
            for (int i = 0; i < n; i++)
            {
                int s = Values[i];
                double h = Bounds.Height * (s == 0 ? 0.22 : s == 1 ? 0.48 : s == 2 ? 0.74 : 1.0);
                g.DrawRectangle(Palette.B(Palette.Sev(s)), null,
                    new Rect(w * i, Bounds.Height - h, Math.Max(1, w - 1.5), h), 1.5, 1.5);
            }
        }
    }
}
