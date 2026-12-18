// Инструменты «по кнопке»: проверка сайта, замер скорости, трассировка,
// сбор диагностики в один файл. Всё синхронное — вызывается из фоновых потоков UI.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace WtfNetWatch
{
#pragma warning disable CS0649 // DTO fields are populated by System.Text.Json from Rust results.
    // Разложенная по этапам проверка сайта: видно, ЧТО именно тормозит или падает —
    // резолвинг имени, установка соединения, TLS или уже сам ответ сервера.
    class SiteResult
    {
        public string Url = "";
        public string Host = "";
        public bool Ok;
        public string Stage = "";        // на каком этапе умерло
        public string Error = "";
        public int Status;
        public double? DnsMs, ConnectMs, TlsMs, TtfbMs, TotalMs;
        public string Ip = "";
        public DateTime At;

        public string Summary()
        {
            if (Ok) return "OK " + Status + " · " + (TotalMs.HasValue ? ((int)TotalMs.Value) + " мс" : "");
            return "ОШИБКА на этапе «" + Stage + "»: " + Error;
        }
    }

#pragma warning restore CS0649
    static class Tools
    {
        public static SiteResult CheckSite(string url, int timeoutMs) => Tools2.CheckSiteDetailed(url, timeoutMs).Basic;
        public static string ExportDiagnostics()
        {
            // Export existing evidence immediately, without starting an unrelated long trace.
            Directory.CreateDirectory(Store.DiagDir());
            string file = Path.Combine(Store.DiagDir(), "diagnostics_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", Cfg.Inv) + ".txt");
            var text = new StringBuilder();
            text.AppendLine("NetWatch " + App.Version + " — диагностический отчёт");
            text.AppendLine("Создан: " + DateTime.Now.ToString("O"));
            text.AppendLine("Ядро: Rust. Интерфейс: исходная Avalonia. Все времена локальные с часовым поясом.");
            text.AppendLine("Интерпретация: отсутствие ответа ICMP не доказывает обрыв; VPN/прокси не считаются причиной без подтверждения.");
            text.AppendLine("Журнал содержит адреса сети; проверьте его перед передачей другим людям.");
            lock (Store.Lock)
            {
                text.AppendLine("Начало сеанса: " + Store.StartedAt.ToString("O"));
                text.AppendLine("Наблюдалось: " + Store.ObservedSeconds.ToString("0.0", Cfg.Inv) + " с; неуспешные интервалы: " + Store.PulseDownSeconds.ToString("0.0", Cfg.Inv) + " с");
                text.AppendLine("Пульс: " + Store.PulseTicks + " проб, " + Store.PulseDownTicks + " неуспешных; полные замеры в памяти: " + Store.Rows.Count);
                text.AppendLine("\nПоследний полный замер (доказательства и рекомендации):");
                if (Store.LatestSample is { } sample) text.AppendLine(System.Text.Json.JsonSerializer.Serialize(sample, NativeBridge.Json));
                else text.AppendLine("Ожидаем первый замер в текущем режиме.");
                if (Store.LastManualIpv6 != null) text.AppendLine("\n" + Store.LastManualIpv6);
                if (Store.LastScheduledIpv6 != null) text.AppendLine("\n" + Store.LastScheduledIpv6);
                text.AppendLine("\nИнциденты сеанса (последние 2000):");
                foreach (var incident in Store.Incidents) text.AppendLine(System.Text.Json.JsonSerializer.Serialize(incident, NativeBridge.Json));
                if (Store.Current != null) text.AppendLine(System.Text.Json.JsonSerializer.Serialize(Store.Current, NativeBridge.Json));
                text.AppendLine("\nПроверки сайтов:");
                foreach (var site in Store.Sites.Values) text.AppendLine(System.Text.Json.JsonSerializer.Serialize(site, NativeBridge.Json));
            }
            text.AppendLine("\nИсходные файлы журнала:");
            foreach (string log in Directory.EnumerateFiles(Cfg.LogDir).Where(p => Path.GetExtension(p) is ".jsonl" or ".csv" or ".log").OrderBy(p => p))
                text.AppendLine(Path.GetFileName(log));
            text.AppendLine("\nJSONL: отдельные пробы, этап/ошибка/время/путь, переходы состояния и ручные тесты. CSV: совместимость с исходными отчётами.");
            File.WriteAllText(file, text.ToString(), new UTF8Encoding(true));
            return file;
        }
    }
}
