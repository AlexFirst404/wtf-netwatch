// Иконки. Не шрифт и не картинки — векторные контуры 24×24, которые рисуются
// обводкой со скруглёнными концами. Так они остаются чёткими на любом масштабе
// и выглядят как системные иконки Apple: тонкая линия, простая геометрия,
// никаких заливок и мелких деталей.

using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace WtfNetWatch.Ui
{
    static class Icons
    {
        // Все контуры нарисованы в квадрате 24×24 с полем в 2 пикселя,
        // чтобы обводка не срезалась по краям.
        static readonly Dictionary<string, string> P = new()
        {
            // навигация
            ["gauge"] = "M3.5 15.5a8.5 8.5 0 1 1 17 0 M12 15.5l4.2-5.2",
            ["chart"] = "M3.5 20.5h17 M6.5 20.5V12 M11 20.5V4.5 M15.5 20.5v-5.5 M20 20.5v-9",
            ["alert"] = "M12 3.6 21 19.4H3z M12 9.6v4.6 M12 17.2h.01",
            ["checks"] = "M4 6.5h9 M4 12h9 M4 17.5h6 M15.5 16.6l2 2 4-4.4",
            ["sliders"] = "M4 7.5h6 M14 7.5h6 M4 16.5h10 M18 16.5h2 M12 7.5a2 2 0 1 0 0-.01 M16 16.5a2 2 0 1 0 0-.01",
            ["external"] = "M14 4.5h5.5V10 M19.5 4.5 12 12 M18 14v4.5a1.5 1.5 0 0 1-1.5 1.5h-11A1.5 1.5 0 0 1 4 18.5v-11A1.5 1.5 0 0 1 5.5 6H10",

            // сеть
            ["wifi"] = "M2.8 9.2a14 14 0 0 1 18.4 0 M6 12.6a9.4 9.4 0 0 1 12 0 M9.2 16a4.8 4.8 0 0 1 5.6 0 M12 19.4h.01",
            ["ethernet"] = "M4 9.5h16v5.5H4z M7.5 15v3 M12 15v3 M16.5 15v3 M9 9.5V6h6v3.5",
            ["router"] = "M3.5 13.5h17v6h-17z M7 16.5h.01 M10.5 16.5h.01 M17 16.5h1.5 M12 10V6.5 M8.8 7.4a4.5 4.5 0 0 1 6.4 0",
            ["globe"] = "M12 3.5a8.5 8.5 0 1 0 0 17 8.5 8.5 0 0 0 0-17 M3.5 12h17 M12 3.5c2.4 2.6 3.6 5.4 3.6 8.5s-1.2 5.9-3.6 8.5 M12 3.5c-2.4 2.6-3.6 5.4-3.6 8.5s1.2 5.9 3.6 8.5",
            ["shield"] = "M12 3.5 19.5 6v6c0 4-3.2 7.2-7.5 8.5C7.7 19.2 4.5 16 4.5 12V6z M9 12.2l2.2 2.2 4-4.2",
            ["lock"] = "M6.5 11h11v9h-11z M9 11V8a3 3 0 0 1 6 0v3 M12 15v2",
            ["dns"] = "M12 4.5c3.6 0 6.5 1.3 6.5 3s-2.9 3-6.5 3-6.5-1.3-6.5-3 2.9-3 6.5-3 M5.5 7.5v9c0 1.7 2.9 3 6.5 3s6.5-1.3 6.5-3v-9 M5.5 12c0 1.7 2.9 3 6.5 3s6.5-1.3 6.5-3",
            ["bolt"] = "M13.5 3.5 6 13.5h5l-.5 7 7.5-10h-5z",
            ["pulse"] = "M3 12.5h4l2.5-6.5 4 13 2.5-6.5h5",
            ["clock"] = "M12 3.5a8.5 8.5 0 1 0 0 17 8.5 8.5 0 0 0 0-17 M12 7.5V12l3 2",
            ["route"] = "M6.5 5.5a2 2 0 1 0 0 .01 M17.5 18.5a2 2 0 1 0 0 .01 M6.5 7.5v4a3 3 0 0 0 3 3h5a3 3 0 0 1 3 3",
            ["download"] = "M12 4v11 M7.5 10.5 12 15l4.5-4.5 M4.5 19.5h15",
            ["gauge-hi"] = "M12 20.5a8.5 8.5 0 1 1 8.5-8.5 M12 12l5-4 M12 20.5v-2",

            // действия и состояния
            ["refresh"] = "M20 12a8 8 0 1 1-2.4-5.7 M20 4v4.5h-4.5",
            ["folder"] = "M3.5 7.5A1.5 1.5 0 0 1 5 6h4l2 2.5h8a1.5 1.5 0 0 1 1.5 1.5v7.5A1.5 1.5 0 0 1 19 19H5a1.5 1.5 0 0 1-1.5-1.5z",
            ["check"] = "M5 12.5 10 17.5 19.5 7",
            ["cross"] = "M6.5 6.5 17.5 17.5 M17.5 6.5 6.5 17.5",
            ["info"] = "M12 3.5a8.5 8.5 0 1 0 0 17 8.5 8.5 0 0 0 0-17 M12 11v5.5 M12 7.8h.01",
            ["drag"] = "M9 7h.01 M15 7h.01 M9 12h.01 M15 12h.01 M9 17h.01 M15 17h.01",
            ["chevron-down"] = "M6.5 9.5 12 15l5.5-5.5",
            ["chevron-right"] = "M9.5 6.5 15 12l-5.5 5.5",
            ["bell"] = "M6.5 10a5.5 5.5 0 0 1 11 0c0 4 1.5 5.5 1.5 5.5H5S6.5 14 6.5 10 M10 19a2.2 2.2 0 0 0 4 0",
            ["window"] = "M3.5 6.5h17v11h-17z M3.5 10h17",
            ["play"] = "M8 5.5 18.5 12 8 18.5z",
        };

        public static Geometry Geo(string name)
        {
            string d;
            if (!P.TryGetValue(name, out d)) d = P["info"];
            return Geometry.Parse(d);
        }

        /// Иконка как элемент интерфейса. Обводка, а не заливка — отсюда лёгкость.
        public static Path Make(string name, double size = 18, IBrush brush = null, double weight = 1.6)
        {
            var scale = size / 24.0;
            return new Path
            {
                Data = Geo(name),
                Stroke = brush ?? new SolidColorBrush(Palette.Muted),
                StrokeThickness = weight / scale,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
                Fill = null,
                Stretch = Stretch.Uniform,
                Width = size,
                Height = size,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
        }
    }
}
