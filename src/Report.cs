// Экспортируемый отчёт из накопленных данных; локальный веб-сервер не нужен.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace WtfNetWatch
{
    static class Report
    {
        // Сон, остановка сбора и большие задержки не считаются успехом или аварией.
        internal static int SampleSeconds(IReadOnlyList<Sample> rows, int index)
        {
            if (index < 0 || index + 1 >= rows.Count || rows[index].Verdict == "GAP") return 0;
            double seconds = (rows[index + 1].Ts - rows[index].Ts).TotalSeconds;
            return seconds > 0 && seconds <= Cfg.FullSeconds * 3 + 5 ? (int)Math.Round(seconds) : 0;
        }

        static string Dur(int sec)
        {
            if (sec < 60) return sec + " c";
            if (sec < 3600) { int m = sec / 60, x = sec % 60; return x > 0 ? m + " мин " + x + " c" : m + " мин"; }
            int h = sec / 3600, mm = (sec % 3600) / 60;
            return mm > 0 ? h + " ч " + mm + " мин" : h + " ч";
        }

        public static string Build()
        {
            var sb = new StringBuilder();
            lock (Store.Lock)
            {
                var rows = Store.Rows;
                sb.Append(@"<!doctype html><html lang='ru'><head><meta charset='utf-8'>
<meta name='viewport' content='width=device-width,initial-scale=1'><title>NetWatch — отчёт о подключении</title><style>
*{box-sizing:border-box;margin:0;padding:0}
body{background:#0a0d12;color:#c9d1d9;font:14px/1.55 'Segoe UI',system-ui,sans-serif}
.wrap{max-width:1100px;margin:0 auto;padding:28px 18px 60px}
h1{font-size:24px;color:#f0f6fc;margin-bottom:4px}
h2{font-size:12px;margin:30px 0 11px;color:#8b949e;text-transform:uppercase;letter-spacing:.1em;font-weight:600}
.sub{color:#8b949e;font-size:13px;margin-bottom:20px}
.kpis{display:grid;grid-template-columns:repeat(auto-fit,minmax(160px,1fr));gap:10px}
.kpi{background:#141920;border:1px solid #232b36;border-radius:12px;padding:13px 15px}
.kpi .k{color:#8b949e;font-size:10.5px;text-transform:uppercase;letter-spacing:.08em}
.kpi .v{font-size:23px;font-weight:700;color:#f0f6fc;margin-top:3px}
.hero{background:linear-gradient(135deg,#1b2431,#141920);border:1px solid #232b36;border-left:5px solid #dc2626;
  border-radius:14px;padding:20px 22px;margin:18px 0}
.hero .t{font-size:11px;letter-spacing:.14em;text-transform:uppercase;color:#8b949e}
.hero .m{font-size:22px;color:#f0f6fc;margin-top:5px;font-weight:700}
.hero .d{color:#a9b3bd;margin-top:9px;font-size:13.5px}
.tbl{overflow-x:auto;background:#141920;border:1px solid #232b36;border-radius:12px}
table{width:100%;border-collapse:collapse;font-size:13px}
th{text-align:left;color:#8b949e;font-weight:600;font-size:10.5px;text-transform:uppercase;letter-spacing:.07em;padding:11px 12px;border-bottom:1px solid #232b36}
td{padding:10px 12px;border-bottom:1px solid #1b2027;vertical-align:top}
tr:last-child td{border-bottom:none}
.nw{white-space:nowrap}
.pill{display:inline-block;padding:2px 9px;border-radius:99px;font-size:11px;font-weight:700;color:#0a0d12;white-space:nowrap}
.bar{height:7px;border-radius:99px;background:#232b36;overflow:hidden;min-width:70px}.bar i{display:block;height:100%}
.fix{color:#8b949e;font-size:12.5px;margin-top:3px}.muted{color:#6e7681;font-size:12.5px}
code{background:#1c2129;padding:1px 6px;border-radius:5px;color:#d2a8ff}
footer{margin-top:34px;padding-top:15px;border-top:1px solid #232b36;color:#48515c;font-size:11.5px}
details{margin-top:10px}summary{cursor:pointer;color:#a9c7ff}pre.incident{white-space:pre-wrap;overflow-wrap:anywhere;font:12px/1.6 'Segoe UI',system-ui,sans-serif;margin:12px 0}
</style></head><body><div class='wrap'>");
                sb.Append("<h1>Отчёт о сетевом подключении</h1>");

                if (rows.Count == 0)
                {
                    sb.Append("<div class='sub'>Данных пока нет — подожди первый полный замер.</div></div></body></html>");
                    return sb.ToString();
                }

                int okSec = 0, badSec = 0, observedSec = 0;
                var byVerdict = new Dictionary<string, int>();
                var byCul = new Dictionary<string, int>();
                for (int index = 0; index < rows.Count; index++)
                {
                    var r = rows[index];
                    if (r.Verdict == "GAP") continue;
                    int step = SampleSeconds(rows, index);
                    if (step == 0) continue;
                    observedSec += step;
                    if (r.Sev == 0) { okSec += step; continue; }
                    badSec += step;
                    int v; byVerdict.TryGetValue(r.Verdict, out v); byVerdict[r.Verdict] = v + step;
                    string c = Verdicts.Culprit(r.Verdict);
                    byCul.TryGetValue(c, out v); byCul[c] = v + step;
                }
                var last = rows[rows.Count - 1];
                sb.Append(string.Format(Cfg.Inv,
                    "<div class='sub'>Наблюдение: <b>{0:dd.MM.yyyy HH:mm:ss}</b> — <b>{1:dd.MM.yyyy HH:mm:ss}</b> · {2} полных замеров · пульс {3} тактов · <code>{4}</code>, роутер <code>{5}</code></div>",
                    rows[0].Ts, last.Ts, rows.Count, Store.PulseTicks, U.Html(last.Iface), U.Html(last.GwIp)));

                var incs = new List<Incident>(Store.Incidents);
                if (Store.Current != null) incs.Add(Store.Current);
                int longest = 0;
                foreach (var i in incs)
                    longest = Math.Max(longest, i.Open ? Math.Max(0, (int)(DateTime.Now - i.Start).TotalSeconds) : i.Seconds);
                double observed = Store.ObservedSeconds, down = Store.PulseDownSeconds;

                sb.Append("<div class='kpis'>");
                sb.Append("<div class='kpi'><div class='k'>Время в норме</div><div class='v'>" + (observedSec > 0 ? Math.Round(100.0 * okSec / observedSec, 2).ToString("0.##", Cfg.Inv) : "—") + " %</div></div>");
                sb.Append("<div class='kpi'><div class='k'>Инцидентов</div><div class='v'>" + incs.Count + "</div></div>");
                sb.Append("<div class='kpi'><div class='k'>Суммарно проблем</div><div class='v' style='font-size:18px'>" + Dur(badSec) + "</div></div>");
                sb.Append("<div class='kpi'><div class='k'>Самый долгий инцидент</div><div class='v' style='font-size:18px'>" + (longest > 0 ? Dur(longest) : "—") + "</div></div>");
                sb.Append("<div class='kpi'><div class='k'>Связь по пульсу</div><div class='v' style='font-size:18px'>" +
                    (observed > 0 ? Math.Round(100.0 * Math.Max(0, observed - down) / observed, 2).ToString("0.##", Cfg.Inv) : "—") + " %</div></div>");
                sb.Append("<div class='kpi'><div class='k'>Без связи, всего</div><div class='v' style='font-size:18px'>" + Dur((int)down) + "</div></div>");
                sb.Append("</div>");

                var culSorted = byCul.OrderByDescending(k => k.Value).ToList();
                string top = culSorted.Count > 0 ? culSorted[0].Key : "";
                bool hasProblems = rows.Any(r => r.Sev > 0 && r.Verdict != "GAP");
                string concl;
                if (badSec <= 0 || top == "")
                    concl = hasProblems
                        ? "Есть проблемные замеры, но пока недостаточно наблюдаемого времени для распределения длительности. Сон компьютера и пропуски сбора исключены."
                        : "В доступных полных замерах проблем не зафиксировано. Это не исключает короткие сбои между проверками. Сон компьютера и пропуски сбора исключены из наблюдаемого времени.";
                else
                {
                    int share = (int)Math.Round(100.0 * culSorted[0].Value / badSec);
                    concl = "Из " + Dur(badSec) + " наблюдаемого времени проблем " + share + "% связано с диагностической группой «" + top + "». Это направление проверки, а не доказанный виновник. Пропуски наблюдения исключены.";
                    if (culSorted.Count > 1)
                        concl += " Остальное: " + string.Join("; ", culSorted.Skip(1).Select(k => k.Key + " — " + Dur(k.Value)).ToArray()) + ".";
                }
                sb.Append("<div class='hero' style='border-left-color:" + (top != "" ? Verdicts.CulpritColor(top) : "#22c55e") + "'>");
                sb.Append("<div class='t'>Основное направление проверки</div><div class='m'>" + U.Html(top != "" ? top : hasProblems ? "Недостаточно данных о длительности" : "Проблем не зафиксировано") + "</div>");
                sb.Append("<div class='d'>" + U.Html(concl) + "</div></div>");

                if (culSorted.Count > 0)
                {
                    sb.Append("<h2>Группы проблем и наблюдаемое время</h2><div class='tbl'><table><tr><th style='width:32%'>Группа проверки</th><th style='width:16%'>Время</th><th style='width:10%'>Доля</th><th></th></tr>");
                    foreach (var kv in culSorted)
                    {
                        double pc = Math.Round(100.0 * kv.Value / badSec, 1);
                        string col = Verdicts.CulpritColor(kv.Key);
                        sb.Append("<tr><td><span class='pill' style='background:" + col + "'>" + U.Html(kv.Key) + "</span></td><td class='nw'>" + Dur(kv.Value) +
                                  "</td><td class='nw'>" + pc.ToString("0.#", Cfg.Inv) + "%</td><td><div class='bar'><i style='width:" + pc.ToString("0.#", Cfg.Inv) + "%;background:" + col + "'></i></div></td></tr>");
                    }
                    sb.Append("</table></div>");

                    sb.Append("<h2>Диагнозы подробно</h2><div class='tbl'><table><tr><th style='width:20%'>Код</th><th style='width:13%'>Время</th><th>Что это и что делать</th></tr>");
                    foreach (var kv in byVerdict.OrderByDescending(k => k.Value))
                    {
                        string col = Verdicts.CulpritColor(Verdicts.Culprit(kv.Key));
                        sb.Append("<tr><td><span class='pill' style='background:" + col + "'>" + U.Html(kv.Key) + "</span></td><td class='nw'>" + Dur(kv.Value) +
                                  "</td><td>" + U.Html(Verdicts.Text(kv.Key)) + "<div class='fix'>" + U.Html(Verdicts.Fix(kv.Key)) + "</div></td></tr>");
                    }
                    sb.Append("</table></div>");
                }

                if (incs.Count > 0)
                {
                    sb.Append("<h2>Все инциденты (" + incs.Count + ")</h2><div class='tbl'><table><tr><th class='nw'>Начало</th><th class='nw'>Длилось</th><th style='width:18%'>Диагноз</th><th>Подробности</th></tr>");
                    for (int i = incs.Count - 1; i >= 0; i--)
                    {
                        var inc = incs[i];
                        string dom = inc.Verdict; int best = -1;
                        foreach (var kv in inc.Mix) if (kv.Value > best) { best = kv.Value; dom = kv.Key; }
                        string col = Verdicts.CulpritColor(Verdicts.Culprit(dom));
                        sb.Append("<tr><td class='nw'>" + inc.Start.ToString("dd.MM HH:mm:ss", Cfg.Inv) + (inc.Open ? " ●" : "") +
                                  "</td><td class='nw'>" + Dur(inc.Open ? (int)(DateTime.Now - inc.Start).TotalSeconds : inc.Seconds) +
                                  "</td><td><span class='pill' style='background:" + col + "'>" + U.Html(dom) + "</span></td><td>" +
                                  U.Html(Verdicts.Text(dom)) + "<div class='fix'>" + U.Html(IncidentDetails.Outcome(inc)) + " · " + inc.SampleCount + " проблемных проверок</div>"
                                  + "<div class='fix'>" + U.Html(inc.Detail) + "</div><details><summary>Контекст, проверки и хронология</summary><pre class='incident'>"
                                  + U.Html(IncidentDetails.Text(inc)) + "</pre></details></td></tr>");
                    }
                    sb.Append("</table></div>");
                }

                if (Store.Sites.Count > 0)
                {
                    sb.Append("<h2>Доступность сайтов</h2><div class='tbl'><table><tr><th>Сайт</th><th class='nw'>Итог</th><th class='nw'>DNS</th><th class='nw'>Соединение</th><th class='nw'>TLS</th><th class='nw'>Ответ</th><th class='nw'>IP</th></tr>");
                    foreach (var kv in Store.Sites.OrderBy(x => x.Key))
                    {
                        var r = kv.Value;
                        sb.Append("<tr><td>" + U.Html(r.Url) + "</td><td class='nw'>" +
                                  (r.Ok ? "OK " + r.Status : U.Html(r.Stage) + ": " + U.Html(r.Error)) + "</td>");
                        sb.Append("<td class='nw'>" + Ms(r.DnsMs) + "</td><td class='nw'>" + Ms(r.ConnectMs) + "</td><td class='nw'>" +
                                  Ms(r.TlsMs) + "</td><td class='nw'>" + Ms(r.TtfbMs) + "</td><td class='nw muted'>" + U.Html(r.Ip) + "</td></tr>");
                    }
                    sb.Append("</table></div>");
                }

                sb.Append("<h2>Факты о подключении</h2><div class='tbl'><table>");
                sb.Append("<tr><td style='width:32%'>Интерфейс</td><td><code>" + U.Html(last.Iface) + "</code> (" + U.Html(last.IfaceType) + "), IP <code>" + U.Html(last.LocalIp) + "</code></td></tr>");
                sb.Append("<tr><td>Роутер</td><td><code>" + U.Html(last.GwIp) + "</code> — проверялся через " + U.Html(last.GwSrc) + "</td></tr>");
                sb.Append("<tr><td>Первый отвечающий узел за роутером</td><td>" + (last.Hop2Ip != "" ? "<code>" + U.Html(last.Hop2Ip) + "</code>" : "<span class='muted'>ответ не получен; возможна фильтрация или туннель</span>") + "</td></tr>");
                sb.Append("<tr><td>Туннель</td><td>" + (last.VpnTunnel
                    ? "трафик идёт через <code>" + U.Html(last.ExitIf) + "</code>, адаптеры: <code>" + U.Html(last.VpnName) + "</code>"
                    : (last.VpnActive ? "адаптеры есть, но трафик идёт напрямую через <code>" + U.Html(last.ExitIf) + "</code>" : "<span class='muted'>не обнаружен</span>")) + "</td></tr>");
                if (last.EpIp != "") sb.Append("<tr><td>Узел VPN</td><td><code>" + U.Html(last.EpIp) + "</code> <span class='muted'>— контрольный адрес; его доступность не гарантирует работу VPN или всех маршрутов</span></td></tr>");
                if (last.EgressIp != "") sb.Append("<tr><td>Внешний IP</td><td><code>" + U.Html(last.EgressIp) + "</code> " + (last.Colo != "" ? "· точка входа " + U.Html(last.Colo) : "") + "</td></tr>");
                sb.Append("<tr><td>Пинг (ICMP)</td><td>" + (last.IcmpTrusted ? "правдоподобен, использовался как метрика качества"
                    : "<span class='muted'>не использовался для общего вывода: ICMP может фильтроваться или обрабатываться туннелем</span>") + "</td></tr>");
                if (last.Mtu > 0) sb.Append("<tr><td>MTU пути</td><td>" + last.Mtu + (last.Mtu < 1400 ? " <span class='muted'>— снижен; сам по себе не доказывает причину сбоя HTTPS</span>" : "") + "</td></tr>");
                if (Store.Speed.Count > 0)
                {
                    var sp = Store.Speed.Select(x => x.Value).ToList();
                    sb.Append("<tr><td>Скорость (замеров " + sp.Count + ")</td><td>мин " + sp.Min().ToString("0.##", Cfg.Inv) +
                              " / медиана " + U.Median(sp).Value.ToString("0.##", Cfg.Inv) +
                              " / макс " + sp.Max().ToString("0.##", Cfg.Inv) + " Мбит/с</td></tr>");
                }
                sb.Append("</table></div>");

                sb.Append("<footer>Сформировано " + DateTime.Now.ToString("dd.MM.yyyy HH:mm:ss", Cfg.Inv) +
                          " · NetWatch " + App.Version +
                          "<br>Результаты отдельных проб и переходы состояния записаны в <code>logs/netwatch-core-*.jsonl</code>; ручные экспорты — в <code>logs/diag</code>.</footer>");
                sb.Append("</div></body></html>");
            }
            return sb.ToString();
        }

        static string Ms(double? v) { return v.HasValue ? ((int)v.Value).ToString(Cfg.Inv) + " мс" : "—"; }
    }
}
