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
        public int PulseSeconds = 1;
        public int FullSeconds = 15;
        public int HeavyMinutes = 5;
        public bool Ipv6Only;
        public bool Ipv6Enabled = false;
        public int Ipv6Minutes = 5;
        public string Ipv6Source = "all";
        public string Ipv6Target = "https://example.com/";

        // ── поведение окна
        public bool MinimizeToTray = true;
        public bool StartMinimized = false;
        public bool CloseToTray = true;
        public string Theme = "dark";
        public bool SidebarCollapsed = false;
        public bool MotionEnabled = true;
        public bool AutoCheckUpdates = true;

        // ── уведомления (свои, не системные)
        public bool NotifyOnOutage = true;
        public bool NotifyOnRecover = true;
        public bool NotifyOnLatency = true;     // задержка выше порога
        public bool NotifyOnVerdict = true;     // сменился диагноз (роутер/провайдер/VPN)
        public bool NotifyOnSite = false;       // сайт из списка стал недоступен
        public bool SoundOnOutage = false;
        public int NotifySeconds = 5;           // сколько висит уведомление
        public string NotifyCorner = "br";      // br, bl, tr, tl

        // ── пороги, по которым бьём тревогу
        public int AlertLatencyMs = 1500;       // отклик выше этого = проблема
        public int AlertJitterMs = 300;         // разброс отклика
        public int AlertLossPct = 20;           // потери по пульсу за минуту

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

        // ── макет «Обзора»
        public string OverviewOrder = "status,pulse,timeline,kpis,tiles,path";
        public string OverviewHidden = "";
        public int OverviewColumns = 1;

        public static string FilePath;

        public static bool ValidSite(string value)
        {
            value = (value ?? "").Trim();
            if (value.Length == 0 || value.Length > 2048) return false;
            return Uri.TryCreate(value.Contains("://") ? value : "https://" + value, UriKind.Absolute, out var uri)
                && (uri.Scheme == "http" || uri.Scheme == "https")
                && !string.IsNullOrEmpty(uri.Host) && string.IsNullOrEmpty(uri.UserInfo);
        }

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
                        // Ключи старой веб-панели читаются без ошибок, но больше не используются.
                        case "port":
                        case "webenabled": break;
                        case "pulseseconds": s.PulseSeconds = Int(v, s.PulseSeconds); break;
                        case "fullseconds": s.FullSeconds = Int(v, s.FullSeconds); break;
                        case "heavyminutes": s.HeavyMinutes = Int(v, s.HeavyMinutes); break;
                        case "ipv6only": s.Ipv6Only = Bool(v, s.Ipv6Only); break;
                        case "ipv6enabled": s.Ipv6Enabled = Bool(v, s.Ipv6Enabled); break;
                        case "ipv6minutes": s.Ipv6Minutes = Int(v, s.Ipv6Minutes); break;
                        case "ipv6source": s.Ipv6Source = v; break;
                        case "ipv6target": s.Ipv6Target = v; break;
                        case "minimizetotray": s.MinimizeToTray = Bool(v, s.MinimizeToTray); break;
                        case "startminimized": s.StartMinimized = Bool(v, s.StartMinimized); break;
                        case "closetotray": s.CloseToTray = Bool(v, s.CloseToTray); break;
                        case "theme": s.Theme = v; break;
                        case "sidebarcollapsed": s.SidebarCollapsed = Bool(v, s.SidebarCollapsed); break;
                        case "motionenabled": s.MotionEnabled = Bool(v, s.MotionEnabled); break;
                        case "autocheckupdates": s.AutoCheckUpdates = Bool(v, s.AutoCheckUpdates); break;
                        case "notifyonoutage": s.NotifyOnOutage = Bool(v, s.NotifyOnOutage); break;
                        case "notifyonrecover": s.NotifyOnRecover = Bool(v, s.NotifyOnRecover); break;
                        case "notifyonlatency": s.NotifyOnLatency = Bool(v, s.NotifyOnLatency); break;
                        case "notifyonverdict": s.NotifyOnVerdict = Bool(v, s.NotifyOnVerdict); break;
                        case "notifyonsite": s.NotifyOnSite = Bool(v, s.NotifyOnSite); break;
                        case "soundonoutage": s.SoundOnOutage = Bool(v, s.SoundOnOutage); break;
                        case "notifyseconds": s.NotifySeconds = Int(v, s.NotifySeconds); break;
                        case "notifycorner": s.NotifyCorner = v; break;
                        case "alertlatencyms": s.AlertLatencyMs = Int(v, s.AlertLatencyMs); break;
                        case "alertjitterms": s.AlertJitterMs = Int(v, s.AlertJitterMs); break;
                        case "alertlosspct": s.AlertLossPct = Int(v, s.AlertLossPct); break;
                        case "overvieworder": s.OverviewOrder = v; break;
                        case "overviewhidden": s.OverviewHidden = v; break;
                        case "overviewcolumns": s.OverviewColumns = Int(v, s.OverviewColumns); break;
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

        public Settings Copy() => (Settings)MemberwiseClone();
        public void Save() => TrySave();

        public bool TrySave()
        {
            Clamp();
            if (string.IsNullOrEmpty(FilePath)) return false;
            string staged = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# Настройки NetWatch. Их можно изменить на вкладке «Настройки».");
                sb.AppendLine();
                sb.AppendLine("pulseSeconds=" + PulseSeconds.ToString(Cfg.Inv));
                sb.AppendLine("fullSeconds=" + FullSeconds.ToString(Cfg.Inv));
                sb.AppendLine("heavyMinutes=" + HeavyMinutes.ToString(Cfg.Inv));
                sb.AppendLine("ipv6Only=" + B(Ipv6Only));
                sb.AppendLine("ipv6Enabled=" + B(Ipv6Enabled));
                sb.AppendLine("ipv6Minutes=" + Ipv6Minutes.ToString(Cfg.Inv));
                sb.AppendLine("ipv6Source=" + Ipv6Source);
                sb.AppendLine("ipv6Target=" + Ipv6Target);
                sb.AppendLine();
                sb.AppendLine("minimizeToTray=" + B(MinimizeToTray));
                sb.AppendLine("startMinimized=" + B(StartMinimized));
                sb.AppendLine("closeToTray=" + B(CloseToTray));
                sb.AppendLine("theme=" + Theme);
                sb.AppendLine("sidebarCollapsed=" + B(SidebarCollapsed));
                sb.AppendLine("motionEnabled=" + B(MotionEnabled));
                sb.AppendLine("autoCheckUpdates=" + B(AutoCheckUpdates));
                sb.AppendLine();
                sb.AppendLine("notifyOnOutage=" + B(NotifyOnOutage));
                sb.AppendLine("notifyOnRecover=" + B(NotifyOnRecover));
                sb.AppendLine("notifyOnLatency=" + B(NotifyOnLatency));
                sb.AppendLine("notifyOnVerdict=" + B(NotifyOnVerdict));
                sb.AppendLine("notifyOnSite=" + B(NotifyOnSite));
                sb.AppendLine("soundOnOutage=" + B(SoundOnOutage));
                sb.AppendLine("notifySeconds=" + NotifySeconds.ToString(Cfg.Inv));
                sb.AppendLine("notifyCorner=" + NotifyCorner);
                sb.AppendLine();
                sb.AppendLine("alertLatencyMs=" + AlertLatencyMs.ToString(Cfg.Inv));
                sb.AppendLine("alertJitterMs=" + AlertJitterMs.ToString(Cfg.Inv));
                sb.AppendLine("alertLossPct=" + AlertLossPct.ToString(Cfg.Inv));
                sb.AppendLine();
                sb.AppendLine("overviewOrder=" + OverviewOrder);
                sb.AppendLine("overviewHidden=" + OverviewHidden);
                sb.AppendLine("overviewColumns=" + OverviewColumns.ToString(Cfg.Inv));
                sb.AppendLine();
                sb.AppendLine("speedTestEnabled=" + B(SpeedTestEnabled));
                sb.AppendLine("speedTestMinutes=" + SpeedTestMinutes.ToString(Cfg.Inv));
                sb.AppendLine();
                sb.AppendLine("siteCheckEnabled=" + B(SiteCheckEnabled));
                sb.AppendLine("siteCheckMinutes=" + SiteCheckMinutes.ToString(Cfg.Inv));
                foreach (string u in Sites) sb.AppendLine("site=" + u);
                if (Sites.Count == 0) sb.AppendLine("site=");
                sb.AppendLine();
                sb.AppendLine("logKeepDays=" + LogKeepDays.ToString(Cfg.Inv));
                File.WriteAllText(staged, sb.ToString(), new UTF8Encoding(true));
                File.Move(staged, FilePath, overwrite: true);
                return true;
            }
            catch { return false; }
            finally { try { File.Delete(staged); } catch { } }
        }

        void Clamp()
        {
            if (PulseSeconds < 1) PulseSeconds = 1;
            if (PulseSeconds > 60) PulseSeconds = 60;
            if (FullSeconds < 5) FullSeconds = 5;
            if (FullSeconds > 600) FullSeconds = 600;
            if (HeavyMinutes < 1) HeavyMinutes = 1;
            Ipv6Minutes = Math.Clamp(Ipv6Minutes, 1, 1440);
            if (SpeedTestMinutes < 5) SpeedTestMinutes = 5;
            if (SiteCheckMinutes < 1) SiteCheckMinutes = 1;
            if (LogKeepDays < 0) LogKeepDays = 0;
            if (Sites == null) Sites = new List<string>();
            if (NotifySeconds < 2) NotifySeconds = 2;
            if (NotifySeconds > 60) NotifySeconds = 60;
            if (AlertLatencyMs < 100) AlertLatencyMs = 100;
            if (AlertJitterMs < 20) AlertJitterMs = 20;
            if (AlertLossPct < 1) AlertLossPct = 1;
            if (AlertLossPct > 100) AlertLossPct = 100;
            if (string.IsNullOrWhiteSpace(NotifyCorner)) NotifyCorner = "br";
            if (string.IsNullOrWhiteSpace(OverviewOrder)) OverviewOrder = "status,pulse,timeline,kpis,tiles,path";
            OverviewColumns = OverviewColumns == 2 ? 2 : 1;
            Theme = Theme is "light" or "system" ? Theme : "dark";
        }

        // Настройки, влияющие на сбор, применяем в общую конфигурацию.
        public void ApplyToCfg()
        {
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
