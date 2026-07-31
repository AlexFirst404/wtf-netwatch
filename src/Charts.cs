// Графики на GDI+. Никаких внешних библиотек — рисуем сами:
// сетка, подписи осей, несколько серий, легенда и подсказка под курсором.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace WtfNetWatch
{
    class Series
    {
        public string Name;
        public Color Color;
        public List<double?> Values = new List<double?>();
        public bool Fill;
        public Series(string name, Color color) { Name = name; Color = color; }
    }

    static class Skin
    {
        public static readonly Color Bg = ColorTranslator.FromHtml("#0d1117");
        public static readonly Color Panel = ColorTranslator.FromHtml("#161b22");
        public static readonly Color Border = ColorTranslator.FromHtml("#21262d");
        public static readonly Color Text = ColorTranslator.FromHtml("#c9d1d9");
        public static readonly Color TextDim = ColorTranslator.FromHtml("#8b949e");
        public static readonly Color TextBright = ColorTranslator.FromHtml("#f0f6fc");
        public static readonly Color Green = ColorTranslator.FromHtml("#22c55e");
        public static readonly Color Yellow = ColorTranslator.FromHtml("#eab308");
        public static readonly Color Orange = ColorTranslator.FromHtml("#f97316");
        public static readonly Color Red = ColorTranslator.FromHtml("#dc2626");
        public static readonly Color RedSoft = ColorTranslator.FromHtml("#f87171");
        public static readonly Color Blue = ColorTranslator.FromHtml("#0ea5e9");
        public static readonly Color Purple = ColorTranslator.FromHtml("#a855f7");
        public static readonly Color Accent = ColorTranslator.FromHtml("#58a6ff");

        public static Color Sev(int s)
        {
            if (s <= 0) return Green;
            if (s == 1) return Yellow;
            if (s == 2) return Orange;
            return Red;
        }
    }

    class LineChart : Control
    {
        public List<Series> Data = new List<Series>();
        public string YUnit = "мс";
        public string Title = "";
        public double? YMaxFixed;
        public List<string> XLabels = new List<string>();
        int hoverIndex = -1;

        public LineChart()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Skin.Panel;
            ForeColor = Skin.Text;
            Font = new Font("Segoe UI", 8.5f);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int n = MaxLen();
            if (n < 2) { hoverIndex = -1; return; }
            var plot = PlotRect();
            if (!plot.Contains(e.Location)) { if (hoverIndex != -1) { hoverIndex = -1; Invalidate(); } return; }
            int idx = (int)Math.Round((double)(e.X - plot.Left) / plot.Width * (n - 1));
            if (idx < 0) idx = 0; if (idx >= n) idx = n - 1;
            if (idx != hoverIndex) { hoverIndex = idx; Invalidate(); }
        }
        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverIndex != -1) { hoverIndex = -1; Invalidate(); }
        }

        int MaxLen()
        {
            int n = 0;
            foreach (var s in Data) if (s.Values.Count > n) n = s.Values.Count;
            return n;
        }

        Rectangle PlotRect()
        {
            int top = Title == "" ? 10 : 26;
            return new Rectangle(46, top, Math.Max(10, Width - 60), Math.Max(10, Height - top - 30));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Skin.Panel);
            using (var pen = new Pen(Skin.Border))
                g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);

            if (Title != "")
                using (var b = new SolidBrush(Skin.TextDim))
                using (var f = new Font("Segoe UI", 8.5f, FontStyle.Bold))
                    g.DrawString(Title.ToUpperInvariant(), f, b, 8, 6);

            int n = MaxLen();
            var plot = PlotRect();
            if (n < 2)
            {
                using (var b = new SolidBrush(Skin.TextDim))
                    g.DrawString("данных пока мало", Font, b, plot.Left + 6, plot.Top + plot.Height / 2 - 8);
                return;
            }

            double max = 1;
            foreach (var s in Data)
                foreach (var v in s.Values)
                    if (v.HasValue && v.Value > max) max = v.Value;
            if (YMaxFixed.HasValue) max = YMaxFixed.Value;
            max = NiceMax(max);

            // сетка и подписи по Y
            using (var grid = new Pen(Skin.Border))
            using (var b = new SolidBrush(Color.FromArgb(150, Skin.TextDim)))
            {
                for (int i = 0; i <= 4; i++)
                {
                    int y = plot.Bottom - (int)(plot.Height * i / 4.0);
                    g.DrawLine(grid, plot.Left, y, plot.Right, y);
                    string lbl = FormatY(max * i / 4.0);
                    var sz = g.MeasureString(lbl, Font);
                    g.DrawString(lbl, Font, b, plot.Left - sz.Width - 4, y - sz.Height / 2);
                }
            }

            // серии
            foreach (var s in Data)
            {
                if (s.Values.Count < 2) continue;
                var pts = new List<PointF>();
                for (int i = 0; i < s.Values.Count; i++)
                {
                    if (!s.Values[i].HasValue) continue;
                    float x = plot.Left + (float)plot.Width * i / (s.Values.Count - 1);
                    float y = plot.Bottom - (float)(plot.Height * Math.Min(s.Values[i].Value, max) / max);
                    pts.Add(new PointF(x, y));
                }
                if (pts.Count < 2) continue;
                if (s.Fill)
                {
                    var poly = new List<PointF>(pts);
                    poly.Add(new PointF(pts[pts.Count - 1].X, plot.Bottom));
                    poly.Add(new PointF(pts[0].X, plot.Bottom));
                    using (var br = new SolidBrush(Color.FromArgb(38, s.Color)))
                        g.FillPolygon(br, poly.ToArray());
                }
                using (var pen = new Pen(s.Color, 1.6f))
                {
                    pen.LineJoin = LineJoin.Round;
                    g.DrawLines(pen, pts.ToArray());
                }
            }

            // подписи по X
            using (var b = new SolidBrush(Color.FromArgb(150, Skin.TextDim)))
            {
                if (XLabels.Count >= 2)
                {
                    g.DrawString(XLabels[0], Font, b, plot.Left, plot.Bottom + 5);
                    var last = XLabels[XLabels.Count - 1];
                    var sz = g.MeasureString(last, Font);
                    g.DrawString(last, Font, b, plot.Right - sz.Width, plot.Bottom + 5);
                }
            }

            // легенда
            int lx = plot.Left + 4, ly = plot.Top + 2;
            foreach (var s in Data)
            {
                using (var br = new SolidBrush(s.Color)) g.FillRectangle(br, lx, ly + 4, 9, 9);
                using (var br = new SolidBrush(Skin.TextDim))
                {
                    g.DrawString(s.Name, Font, br, lx + 12, ly);
                    lx += 14 + (int)g.MeasureString(s.Name, Font).Width + 10;
                }
            }

            // подсказка под курсором
            if (hoverIndex >= 0 && hoverIndex < n)
            {
                float hx = plot.Left + (float)plot.Width * hoverIndex / (n - 1);
                using (var pen = new Pen(Color.FromArgb(70, Skin.Text))) g.DrawLine(pen, hx, plot.Top, hx, plot.Bottom);
                var lines = new List<string>();
                if (hoverIndex < XLabels.Count) lines.Add(XLabels[hoverIndex]);
                foreach (var s in Data)
                {
                    if (hoverIndex >= s.Values.Count) continue;
                    var v = s.Values[hoverIndex];
                    lines.Add(s.Name + ": " + (v.HasValue ? FormatY(v.Value) : "—"));
                }
                float w = 0, h = 4;
                foreach (string l in lines) { var sz = g.MeasureString(l, Font); if (sz.Width > w) w = sz.Width; h += sz.Height; }
                w += 12;
                float bx = hx + 10; if (bx + w > plot.Right) bx = hx - w - 10;
                float by = plot.Top + 6;
                using (var br = new SolidBrush(Color.FromArgb(235, 20, 25, 32))) g.FillRectangle(br, bx, by, w, h);
                using (var pen = new Pen(Skin.Border)) g.DrawRectangle(pen, bx, by, w, h);
                float ty = by + 2;
                foreach (string l in lines)
                {
                    using (var br = new SolidBrush(Skin.Text)) g.DrawString(l, Font, br, bx + 6, ty);
                    ty += g.MeasureString(l, Font).Height;
                }
                foreach (var s in Data)
                {
                    if (hoverIndex >= s.Values.Count) continue;
                    var v = s.Values[hoverIndex];
                    if (!v.HasValue) continue;
                    float y = plot.Bottom - (float)(plot.Height * Math.Min(v.Value, max) / max);
                    using (var br = new SolidBrush(s.Color)) g.FillEllipse(br, hx - 3, y - 3, 6, 6);
                }
            }
        }

        string FormatY(double v)
        {
            if (YUnit == "%") return Math.Round(v).ToString("0", Cfg.Inv) + "%";
            if (v >= 1000) return Math.Round(v).ToString("0", Cfg.Inv);
            if (v >= 100) return Math.Round(v).ToString("0", Cfg.Inv);
            return Math.Round(v, 1).ToString("0.#", Cfg.Inv);
        }

        static double NiceMax(double v)
        {
            if (v <= 0) return 1;
            double[] steps = { 1, 2, 2.5, 5, 10 };
            double mag = Math.Pow(10, Math.Floor(Math.Log10(v)));
            foreach (double s in steps)
                if (v <= s * mag) return s * mag;
            return 10 * mag;
        }
    }

    // Полоса пульса: одно деление — один такт. Зелёное вверх, красное на всю высоту.
    class PulseStrip : Control
    {
        public List<bool> Values = new List<bool>();
        public string Caption = "";

        public PulseStrip()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Skin.Panel;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Skin.Panel);
            using (var pen = new Pen(Skin.Border)) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            int n = Values.Count;
            if (n == 0) return;
            float w = (float)(Width - 8) / n;
            for (int i = 0; i < n; i++)
            {
                float x = 4 + w * i;
                float bw = Math.Max(1f, w - 0.6f);
                if (Values[i])
                {
                    float h = (Height - 8) * 0.38f;
                    using (var br = new SolidBrush(Skin.Green)) g.FillRectangle(br, x, Height - 4 - h, bw, h);
                }
                else
                {
                    using (var br = new SolidBrush(Skin.Red)) g.FillRectangle(br, x, 4, bw, Height - 8);
                }
            }
        }
    }

    // Лента дня: цвет = серьёзность худшего замера в этом отрезке времени.
    class Timeline : Control
    {
        public List<int> Values = new List<int>();

        public Timeline()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Skin.Panel;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Skin.Panel);
            using (var pen = new Pen(Skin.Border)) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            int n = Values.Count;
            if (n == 0) return;
            float w = (float)(Width - 6) / n;
            for (int i = 0; i < n; i++)
            {
                Color c = Values[i] < 0 ? Skin.Border : Skin.Sev(Values[i]);
                using (var br = new SolidBrush(c))
                    g.FillRectangle(br, 3 + w * i, 3, Math.Max(1f, w), Height - 6);
            }
        }
    }
}
