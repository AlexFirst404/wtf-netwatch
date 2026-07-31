// Настройки программы: модель, чтение и запись.
//
// Формат файла намеренно простой — «ключ=значение» построчно. JSON тут не нужен:
// парсер пришлось бы писать руками (внешних библиотек у нас нет), а выгоды ноль.
// Файл лежит рядом с exe; если папка защищена от записи — в профиле пользователя.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace WtfNetWatch
{
    class Settings
    {
        // ── сеть и опрос
        public int Port = 8777;
        public int PulseSeconds = 1;
        public int FullSeconds = 15;
        public int HeavyMinutes = 5;

        // ── поведение окна
        public bool MinimizeToTray = true;
        public bool StartMinimized = false;
        public bool CloseToTray = true;

        // ── уведомления
        public bool NotifyOnOutage = true;
        public bool NotifyOnRecover = true;
        public bool SoundOnOutage = false;

        // ── веб-панель
        public bool WebEnabled = true;

        // ── замер скорости
        public bool SpeedTestEnabled = false;
        public int SpeedTestMinutes = 60;

        // ── проверка сайтов
        public bool SiteCheckEnabled = true;
        public int SiteCheckMinutes = 5;
        public List<string> Sites = new List<string> {
            "https://www.google.com",
            "https://ya.ru",
            "https://github.com"
        };

        // ── хранение логов
        public int LogKeepDays = 14;

        public static string FilePath;

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (FilePath == null || !File.Exists(FilePath)) return s;
                var sites = new List<string>();
                bool sawSites = false;
                foreach (string raw in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    switch (k)
                    {
                        case "port": s.Port = Int(v, s.Port); break;
                        case "pulseseconds": s.PulseSeconds = Int(v, s.PulseSeconds); break;
                        case "fullseconds": s.FullSeconds = Int(v, s.FullSeconds); break;
                        case "heavyminutes": s.HeavyMinutes = Int(v, s.HeavyMinutes); break;
                        case "minimizetotray": s.MinimizeToTray = Bool(v, s.MinimizeToTray); break;
                        case "startminimized": s.StartMinimized = Bool(v, s.StartMinimized); break;
                        case "closetotray": s.CloseToTray = Bool(v, s.CloseToTray); break;
                        case "notifyonoutage": s.NotifyOnOutage = Bool(v, s.NotifyOnOutage); break;
                        case "notifyonrecover": s.NotifyOnRecover = Bool(v, s.NotifyOnRecover); break;
                        case "soundonoutage": s.SoundOnOutage = Bool(v, s.SoundOnOutage); break;
                        case "webenabled": s.WebEnabled = Bool(v, s.WebEnabled); break;
                        case "speedtestenabled": s.SpeedTestEnabled = Bool(v, s.SpeedTestEnabled); break;
                        case "speedtestminutes": s.SpeedTestMinutes = Int(v, s.SpeedTestMinutes); break;
                        case "sitecheckenabled": s.SiteCheckEnabled = Bool(v, s.SiteCheckEnabled); break;
                        case "sitecheckminutes": s.SiteCheckMinutes = Int(v, s.SiteCheckMinutes); break;
                        case "logkeepdays": s.LogKeepDays = Int(v, s.LogKeepDays); break;
                        case "site": sawSites = true; if (v.Length > 0) sites.Add(v); break;
                    }
                }
                if (sawSites) s.Sites = sites;
            }
            catch { }
            s.Clamp();
            return s;
        }

        public void Save()
        {
            Clamp();
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# WTF NetWatch — настройки. Меняются из программы (вкладка «Настройки»).");
                sb.AppendLine();
                sb.AppendLine("port=" + Port.ToString(Cfg.Inv));
                sb.AppendLine("pulseSeconds=" + PulseSeconds.ToString(Cfg.Inv));
                sb.AppendLine("fullSeconds=" + FullSeconds.ToString(Cfg.Inv));
                sb.AppendLine("heavyMinutes=" + HeavyMinutes.ToString(Cfg.Inv));
                sb.AppendLine();
                sb.AppendLine("minimizeToTray=" + B(MinimizeToTray));
                sb.AppendLine("startMinimized=" + B(StartMinimized));
                sb.AppendLine("closeToTray=" + B(CloseToTray));
                sb.AppendLine();
                sb.AppendLine("notifyOnOutage=" + B(NotifyOnOutage));
                sb.AppendLine("notifyOnRecover=" + B(NotifyOnRecover));
                sb.AppendLine("soundOnOutage=" + B(SoundOnOutage));
                sb.AppendLine();
                sb.AppendLine("webEnabled=" + B(WebEnabled));
                sb.AppendLine();
                sb.AppendLine("speedTestEnabled=" + B(SpeedTestEnabled));
                sb.AppendLine("speedTestMinutes=" + SpeedTestMinutes.ToString(Cfg.Inv));
                sb.AppendLine();
                sb.AppendLine("siteCheckEnabled=" + B(SiteCheckEnabled));
                sb.AppendLine("siteCheckMinutes=" + SiteCheckMinutes.ToString(Cfg.Inv));
                foreach (string u in Sites) sb.AppendLine("site=" + u);
                sb.AppendLine();
                sb.AppendLine("logKeepDays=" + LogKeepDays.ToString(Cfg.Inv));
                File.WriteAllText(FilePath, sb.ToString(), new UTF8Encoding(true));
            }
            catch { }
        }

        void Clamp()
        {
            if (Port < 1 || Port > 65500) Port = 8777;
            if (PulseSeconds < 1) PulseSeconds = 1;
            if (PulseSeconds > 60) PulseSeconds = 60;
            if (FullSeconds < 5) FullSeconds = 5;
            if (FullSeconds > 600) FullSeconds = 600;
            if (HeavyMinutes < 1) HeavyMinutes = 1;
            if (SpeedTestMinutes < 5) SpeedTestMinutes = 5;
            if (SiteCheckMinutes < 1) SiteCheckMinutes = 1;
            if (LogKeepDays < 0) LogKeepDays = 0;
            if (Sites == null) Sites = new List<string>();
        }

        // Настройки, влияющие на сбор, применяем в общую конфигурацию.
        public void ApplyToCfg()
        {
            Cfg.Port = Port;
            Cfg.PulseSeconds = PulseSeconds;
            Cfg.FullSeconds = FullSeconds;
            Cfg.HeavyMinutes = HeavyMinutes;
        }

        static string B(bool b) { return b ? "true" : "false"; }
        static int Int(string v, int def) { int r; return int.TryParse(v, NumberStyles.Integer, Cfg.Inv, out r) ? r : def; }
        static bool Bool(string v, bool def)
        {
            v = v.ToLowerInvariant();
            if (v == "true" || v == "1" || v == "yes" || v == "да") return true;
            if (v == "false" || v == "0" || v == "no" || v == "нет") return false;
            return def;
        }
    }
}
