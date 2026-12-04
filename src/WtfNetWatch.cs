// Presentation helpers only. All network probes, classification and tools are implemented in Rust.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace WtfNetWatch
{
    static class Cfg
    {
        public static int PulseSeconds = 1, FullSeconds = 15, HeavyMinutes = 5;
        public static string BaseDir = "", LogDir = "";
        public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    }
    static class U
    {
        public static string Num(double? v, int digits)
        {
            if (!v.HasValue) return "";
            return v.Value.ToString("F" + digits.ToString(Cfg.Inv), Cfg.Inv);
        }
        public static string Flag(bool? b)
        {
            if (!b.HasValue) return "";
            return b.Value ? "1" : "0";
        }
        public static string CsvEsc(string s)
        {
            if (s == null) return "";
            if (s.IndexOf('"') >= 0 || s.IndexOf(',') >= 0 || s.IndexOf('\n') >= 0 || s.IndexOf('\r') >= 0)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }
        public static string Html(string s)
        {
            if (s == null) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }
        public static string Json(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder();
            foreach (char c in s)
            {
                if (c == '"') sb.Append("\\\"");
                else if (c == '\\') sb.Append("\\\\");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c < 32) sb.Append("\\u").Append(((int)c).ToString("x4", Cfg.Inv));
                else sb.Append(c);
            }
            return sb.ToString();
        }
        public static double? Median(List<double> a)
        {
            if (a == null || a.Count == 0) return null;
            var s = new List<double>(a); s.Sort();
            return s[s.Count / 2];
        }
        public static void Append(string path, string text)
        {
            for (int i = 0; i < 3; i++)
            {
                try { File.AppendAllText(path, text, new UTF8Encoding(true)); return; }
                catch (IOException) { Thread.Sleep(60); }
                catch { return; }
            }
        }
    }
    class VInfo
    {
        public int Sev;
        public string Text, Fix, Culprit;
        public VInfo(int sev, string text, string fix, string culprit = "Уточняется")
        { Sev = sev; Text = text; Fix = fix; Culprit = culprit; }
    }

    static class Verdicts
    {
        public static readonly ConcurrentDictionary<string, VInfo> All = new(StringComparer.Ordinal);
        static Verdicts()
        {
            All["OK"] = new(0, "связь доступна", "Контрольные проверки проходят.", "Связь доступна");
            All["GAP"] = new(0, "нет наблюдений за этот промежуток", "Компьютер мог спать или приложение было приостановлено.");
            All["CORE_ERROR"] = new(3, "ошибка диагностического ядра", "Смотрите crash.log. Состояние интернета по этой ошибке определить нельзя.");
        }
        public static int Sev(string code) => All.TryGetValue(code, out var item) ? item.Sev : 2;
        public static string Text(string code) => All.TryGetValue(code, out var item) ? item.Text : code;
        public static string Fix(string code) => All.TryGetValue(code, out var item) ? item.Fix : "Смотрите результаты отдельных проверок в журнале.";
        public static string Culprit(string code) => All.TryGetValue(code, out var item) ? item.Culprit : "Уточняется";
        public static string CulpritColor(string name) => name switch
        {
            "Роутер / локальная сеть" => "#e0803c", "Провайдер" => "#d8434f",
            "VPN" => "#8b5cf6", "DNS" => "#eab308", "Прокси / MTU / TLS" => "#0ea5e9",
            "Этот компьютер" => "#ec4899", _ => "#94a3b8"
        };
    }
}