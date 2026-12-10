using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace WtfNetWatch.Ui
{
    static class Icons
    {
        // A shared 24 × 24 viewbox keeps the glyph proportions consistent at every size.
        static readonly Dictionary<string, Geometry> Geometries = new Dictionary<string, string>
        {
            ["gauge"] = "M3 17a9 9 0 1 1 18 0v2H3z M12 8.5V10 M6.8 11l1 1 M17.2 11l-1 1 M12 16l3-3",
            ["chart"] = "M4 4v14a2 2 0 0 0 2 2h14 M7.5 15l4-4 3.2 2.1L20 7.5",
            ["alert"] = "M10.6 4.7a1.6 1.6 0 0 1 2.8 0l7.2 12.6a1.6 1.6 0 0 1-1.4 2.4H4.8a1.6 1.6 0 0 1-1.4-2.4z M12 9.5v4.3 M12 16.8h.01",
            ["checks"] = "M3.5 6.5l1.5 1.5 3-3 M11 7h9 M3.5 12l1.5 1.5 3-3 M11 12.5h9 M3.5 17.5 5 19l3-3 M11 18h9",
            ["sliders"] = "M3.5 6h3 M10.5 6h10 M3.5 12h10 M17.5 12h3 M3.5 18h5 M12.5 18h8 M10.5 6a2 2 0 1 1-4 0 2 2 0 0 1 4 0 M17.5 12a2 2 0 1 1-4 0 2 2 0 0 1 4 0 M12.5 18a2 2 0 1 1-4 0 2 2 0 0 1 4 0",
            ["sidebar-close"] = "M5 5h14a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7a2 2 0 0 1 2-2 M9 5v14 M15.5 9.5 13 12l2.5 2.5",
            ["sidebar-open"] = "M5 5h14a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7a2 2 0 0 1 2-2 M9 5v14 M13.5 9.5 16 12l-2.5 2.5",

            ["wifi"] = "M3 8.7a14 14 0 0 1 18 0 M6.4 12.2a8.8 8.8 0 0 1 11.2 0 M9.6 15.7a3.8 3.8 0 0 1 4.8 0 M12 19h.01",
            ["ethernet"] = "M5 5h14a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7a2 2 0 0 1 2-2z M7 9h10v5h-3v2h-4v-2H7z M10 9v2 M14 9v2",
            ["router"] = "M5.5 12h13a2.5 2.5 0 0 1 2.5 2.5v3a2.5 2.5 0 0 1-2.5 2.5h-13A2.5 2.5 0 0 1 3 17.5v-3A2.5 2.5 0 0 1 5.5 12z M7 16h.01 M11 16h.01 M15 16h3 M12 12V8 M8.7 6.5a4.7 4.7 0 0 1 6.6 0",
            ["globe"] = "M20.5 12a8.5 8.5 0 1 1-17 0 8.5 8.5 0 0 1 17 0z M3.5 12h17 M12 3.5C9.8 5.8 8.7 8.8 8.7 12s1.1 6.2 3.3 8.5c2.2-2.3 3.3-5.3 3.3-8.5S14.2 5.8 12 3.5z",
            ["shield"] = "M12 3.5l7.2 3.1v4.8c0 3.9-2.5 7-7.2 9.1-4.7-2.1-7.2-5.2-7.2-9.1V6.6z M8.9 12l2 2.1 4.3-4.3",
            ["lock"] = "M7 10h10a2 2 0 0 1 2 2v6a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2v-6a2 2 0 0 1 2-2z M8 10V7a4 4 0 0 1 8 0v3 M12 14v2",
            ["dns"] = "M5.5 4.5h13a2 2 0 0 1 2 2v3a2 2 0 0 1-2 2h-13a2 2 0 0 1-2-2v-3a2 2 0 0 1 2-2z M5.5 13h13a2 2 0 0 1 2 2v2.5a2 2 0 0 1-2 2h-13a2 2 0 0 1-2-2V15a2 2 0 0 1 2-2z M7.7 8h.01 M7.7 16.2h.01 M12 8h4.5 M12 16.2h4.5",
            ["bolt"] = "M13.5 3.5l-8 9.8h5.3l-.5 7.2 8.2-10.2h-5.4z",
            ["pulse"] = "M3.5 12h4.2l2.5-6 3.8 12 2.5-6h4",
            ["clock"] = "M20.5 12a8.5 8.5 0 1 1-17 0 8.5 8.5 0 0 1 17 0z M12 7.7v4.7l3 1.7",
            ["route"] = "M8.2 6a2.2 2.2 0 1 1-4.4 0 2.2 2.2 0 0 1 4.4 0 M20.2 18a2.2 2.2 0 1 1-4.4 0 2.2 2.2 0 0 1 4.4 0 M6 8.2v1.3A2.5 2.5 0 0 0 8.5 12h7a2.5 2.5 0 0 1 2.5 2.5v1.3",
            ["download"] = "M12 4v10.5 M8 10.5l4 4 4-4 M4 15v2.5a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V15",

            ["refresh"] = "M20 11a8 8 0 0 0-13.6-5.7L4 7.7 M4 3.8v4h4 M4 13a8 8 0 0 0 13.6 5.7l2.4-2.4 M20 20.2v-4h-4",
            ["folder"] = "M5.5 5.5h4.8L12 8h6.5a2 2 0 0 1 2 2v7a2 2 0 0 1-2 2h-13a2 2 0 0 1-2-2V7.5a2 2 0 0 1 2-2z",
            ["scan"] = "M8 4H5.5A1.5 1.5 0 0 0 4 5.5V8 M16 4h2.5A1.5 1.5 0 0 1 20 5.5V8 M4 16v2.5A1.5 1.5 0 0 0 5.5 20H8 M20 16v2.5a1.5 1.5 0 0 1-1.5 1.5H16 M8 12h8",
            ["ping"] = "M12 3.5a8.5 8.5 0 1 0 8.5 8.5 M12 7.5a4.5 4.5 0 1 0 4.5 4.5 M12 12l6.5-6.5 M17.5 5.5h1v1",
            ["report"] = "M8 3.5h6l4.5 4.7V19a1.5 1.5 0 0 1-1.5 1.5H7A1.5 1.5 0 0 1 5.5 19V6A2.5 2.5 0 0 1 8 3.5z M14 3.5V8h4.5 M9 12.5h6 M9 16.5h6",
            ["external"] = "M13 5h6v6 M19 5l-8 8 M10 6H6.5A1.5 1.5 0 0 0 5 7.5v10A1.5 1.5 0 0 0 6.5 19h10a1.5 1.5 0 0 0 1.5-1.5V14",
            ["cross"] = "M6.5 6.5l11 11 M17.5 6.5l-11 11",
            ["info"] = "M20.5 12a8.5 8.5 0 1 1-17 0 8.5 8.5 0 0 1 17 0z M12 11.3v5 M12 7.7h.01",
            ["drag"] = "M9 6.5h.01 M15 6.5h.01 M9 12h.01 M15 12h.01 M9 17.5h.01 M15 17.5h.01"
        }.ToDictionary(pair => pair.Key, pair => Geometry.Parse(pair.Value), StringComparer.Ordinal);

        public static VectorIcon Make(string name, double size = 18, IBrush brush = null, double weight = 2.15) =>
            new(Geometries.GetValueOrDefault(name, Geometries["info"]), size, brush, weight);
    }

    sealed class VectorIcon : Control
    {
        public static readonly StyledProperty<IBrush> StrokeProperty =
            AvaloniaProperty.Register<VectorIcon, IBrush>(nameof(Stroke));

        static VectorIcon() => AffectsRender<VectorIcon>(StrokeProperty);

        readonly Geometry geometry;
        readonly double weight;

        public IBrush Stroke
        {
            get => GetValue(StrokeProperty);
            set => SetValue(StrokeProperty, value);
        }

        public VectorIcon(Geometry geometry, double size, IBrush brush, double weight)
        {
            this.geometry = geometry;
            this.weight = weight;
            if (brush != null) Stroke = brush;
            Width = Height = size;
            VerticalAlignment = VerticalAlignment.Center;
            IsHitTestVisible = false;
        }

        public override void Render(DrawingContext context)
        {
            double side = Math.Min(Bounds.Width, Bounds.Height);
            if (side <= 0 || Stroke == null)
                return;

            using var offset = context.PushTransform(Matrix.CreateTranslation((Bounds.Width - side) / 2, (Bounds.Height - side) / 2));
            using var viewbox = context.PushTransform(Matrix.CreateScale(side / 24, side / 24));
            var pen = new Pen(Stroke, weight, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            context.DrawGeometry(null, pen, geometry);
        }
    }
}
