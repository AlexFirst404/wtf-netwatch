// Локальная веб-панель: тот же набор данных, что и в окне программы,
// но доступный из браузера — в том числе с телефона в той же сети.
//
// Во встроенном HTML/JS НЕТ двойных кавычек: атрибуты в одинарных, строки в JS
// через обратные апострофы. Так verbatim-строка C# остаётся читаемой.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;

namespace WtfNetWatch
{
    static class Web
    {
        public static int BoundPort;
        static HttpListener listener;
        static Thread loopThread;

        public static bool Start(int wantPort)
        {
            for (int p = wantPort; p <= wantPort + 5; p++)
            {
                try
                {
                    var l = new HttpListener();
                    l.Prefixes.Add("http://localhost:" + p.ToString(Cfg.Inv) + "/");
                    l.Start();
                    listener = l; BoundPort = p;
                    loopThread = new Thread(Loop); loopThread.IsBackground = true; loopThread.Start();
                    return true;
                }
                catch { }
            }
            return false;
        }

        public static void Stop()
        {
            try { if (listener != null) { listener.Stop(); listener.Close(); } } catch { }
            listener = null;
        }

        static void Loop()
        {
            var self = listener;
            while (self != null && self.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = self.GetContext(); }
                catch { break; }
                try
                {
                    string path = ctx.Request.Url.AbsolutePath;
                    if (path == "/api/state" || path == "/api/state/") Send(ctx, StateJson(), "application/json; charset=utf-8", 200);
                    else if (path == "/report" || path == "/report/") Send(ctx, Report.Build(), "text/html; charset=utf-8", 200);
                    else if (path == "/favicon.ico") Send(ctx, "", "image/x-icon", 204);
                    else if (path == "/" || path == "") Send(ctx, Page, "text/html; charset=utf-8", 200);
                    else Send(ctx, "not found", "text/plain; charset=utf-8", 404);
                }
                catch { try { Send(ctx, "error", "text/plain; charset=utf-8", 500); } catch { } }
            }
        }

        static void Send(HttpListenerContext ctx, string body, string type, int code)
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.StatusCode = code;
                ctx.Response.ContentType = type;
                ctx.Response.Headers["Cache-Control"] = "no-store";
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            }
            catch { }
            finally { try { ctx.Response.OutputStream.Close(); } catch { } }
        }

        // ─────────────────────────────────────────────────────────────────────
        static void Kv(StringBuilder sb, string k, string v, bool quoted)
        {
            if (sb.Length > 1) sb.Append(',');
            sb.Append('"').Append(k).Append("\":");
            if (quoted) sb.Append('"').Append(U.Json(v)).Append('"');
            else sb.Append(string.IsNullOrEmpty(v) ? "null" : v);
        }
        static void S(StringBuilder sb, string k, string v) { Kv(sb, k, v, true); }
        static void N(StringBuilder sb, string k, double? v) { Kv(sb, k, v.HasValue ? v.Value.ToString("0.##", Cfg.Inv) : "", false); }
        static void I(StringBuilder sb, string k, int v) { Kv(sb, k, v.ToString(Cfg.Inv), false); }
        static void B(StringBuilder sb, string k, bool v) { Kv(sb, k, v ? "true" : "false", false); }
        static void B3(StringBuilder sb, string k, bool? v) { Kv(sb, k, v.HasValue ? (v.Value ? "true" : "false") : "", false); }
        static void Raw(StringBuilder sb, string k, string raw) { Kv(sb, k, raw, false); }

        static string Arr(IEnumerable<double?> vals)
        {
            var sb = new StringBuilder("[");
            foreach (var v in vals)
            {
                if (sb.Length > 1) sb.Append(',');
                sb.Append(v.HasValue ? v.Value.ToString("0.##", Cfg.Inv) : "null");
            }
            return sb.Append(']').ToString();
        }
        static string ArrS(IEnumerable<string> vals)
        {
            var sb = new StringBuilder("[");
            foreach (var v in vals)
            {
                if (sb.Length > 1) sb.Append(',');
                sb.Append('"').Append(U.Json(v)).Append('"');
            }
            return sb.Append(']').ToString();
        }

        public static string StateJson()
        {
            var sb = new StringBuilder("{");
            lock (Store.Lock)
            {
                S(sb, "now", DateTime.Now.ToString("HH:mm:ss", Cfg.Inv));
                S(sb, "version", App.Version);
                I(sb, "port", BoundPort);

                var pulse = Store.Pulse;
                bool have = pulse.Count > 0;
                B(sb, "pulseHave", have);
                int take = Math.Min(180, pulse.Count);
                var strip = new StringBuilder("[");
                var pms = new List<double?>();
                for (int i = pulse.Count - take; i < pulse.Count; i++)
                {
                    if (strip.Length > 1) strip.Append(',');
                    strip.Append(pulse[i].Up ? '1' : '0');
                    pms.Add(pulse[i].Up ? pulse[i].Ms : null);
                }
                strip.Append(']');
                Raw(sb, "pulseStrip", strip.ToString());
                Raw(sb, "pulseMsHist", Arr(pms));
                B3(sb, "pulseUp", have ? (bool?)pulse[pulse.Count - 1].Up : null);
                N(sb, "pulseMs", have ? pulse[pulse.Count - 1].Ms : null);
                N(sb, "jitter", Store.PulseJitter());
                int downFor = 0;
                if (have && !pulse[pulse.Count - 1].Up)
                    for (int i = pulse.Count - 1; i >= 0 && !pulse[i].Up; i--) downFor++;
                I(sb, "pulseDown", downFor);
                I(sb, "pulseTicks", Store.PulseTicks);
                I(sb, "pulseDownTicks", Store.PulseDownTicks);
                int stripDown = 0;
                for (int i = pulse.Count - take; i < pulse.Count; i++) if (!pulse[i].Up) stripDown++;
                I(sb, "stripDown", stripDown);
                S(sb, "mtbf", Store.Mtbf());

                // сайты
                var sites = new StringBuilder("[");
                foreach (var kv in Store.Sites.OrderBy(x => x.Key))
                {
                    var r = kv.Value;
                    if (sites.Length > 1) sites.Append(',');
                    sites.Append("{\"url\":\"").Append(U.Json(r.Url))
                         .Append("\",\"ok\":").Append(r.Ok ? "true" : "false")
                         .Append(",\"status\":").Append(r.Status)
                         .Append(",\"stage\":\"").Append(U.Json(r.Stage))
                         .Append("\",\"error\":\"").Append(U.Json(r.Error))
                         .Append("\",\"ip\":\"").Append(U.Json(r.Ip))
                         .Append("\",\"dns\":").Append(r.DnsMs.HasValue ? ((int)r.DnsMs.Value).ToString(Cfg.Inv) : "null")
                         .Append(",\"conn\":").Append(r.ConnectMs.HasValue ? ((int)r.ConnectMs.Value).ToString(Cfg.Inv) : "null")
                         .Append(",\"tls\":").Append(r.TlsMs.HasValue ? ((int)r.TlsMs.Value).ToString(Cfg.Inv) : "null")
                         .Append(",\"resp\":").Append(r.TtfbMs.HasValue ? ((int)r.TtfbMs.Value).ToString(Cfg.Inv) : "null")
                         .Append(",\"total\":").Append(r.TotalMs.HasValue ? ((int)r.TotalMs.Value).ToString(Cfg.Inv) : "null")
                         .Append('}');
                }
                Raw(sb, "sites", sites.Append(']').ToString());
                N(sb, "speed", Store.LastSpeed);

                var rows = Store.Rows;
                if (rows.Count == 0)
                {
                    B(sb, "ready", false);
                    S(sb, "message", "Полный замер ещё идёт. Пульс уже работает.");
                    sb.Append('}');
                    return sb.ToString();
                }
                B(sb, "ready", true);
                var last = rows[rows.Count - 1];
                int step = Cfg.FullSeconds;
                int age = (int)(DateTime.Now - last.Ts).TotalSeconds;
                I(sb, "age", age);
                B(sb, "live", age <= step * 3 + 10);
                I(sb, "step", step);
                S(sb, "verdict", last.Verdict);
                S(sb, "verdictText", Verdicts.Text(last.Verdict));
                S(sb, "fix", Verdicts.Fix(last.Verdict));
                I(sb, "sev", last.Sev);
                S(sb, "detail", last.Detail);
                S(sb, "at", last.Ts.ToString("HH:mm:ss", Cfg.Inv));
                S(sb, "since", rows[0].Ts.ToString("HH:mm:ss", Cfg.Inv));
                I(sb, "total", rows.Count);

                int okN = 0, badSec = 0;
                var byCul = new Dictionary<string, int>();
                foreach (var r in rows)
                {
                    if (r.Sev == 0) { okN++; continue; }
                    if (r.Verdict == "GAP") continue;
                    badSec += step;
                    string c = Verdicts.Culprit(r.Verdict);
                    int v; byCul.TryGetValue(c, out v); byCul[c] = v + step;
                }
                Raw(sb, "okPct", Math.Round(100.0 * okN / rows.Count, 2).ToString("0.##", Cfg.Inv));
                I(sb, "badSec", badSec);

                var culSorted = byCul.OrderByDescending(k => k.Value).ToList();
                var cul = new StringBuilder("[");
                foreach (var kv in culSorted)
                {
                    if (cul.Length > 1) cul.Append(',');
                    cul.Append("{\"name\":\"").Append(U.Json(kv.Key)).Append("\",\"sec\":").Append(kv.Value)
                       .Append(",\"color\":\"").Append(Verdicts.CulpritColor(kv.Key)).Append("\"}");
                }
                Raw(sb, "byCulprit", cul.Append(']').ToString());
                S(sb, "topCulprit", culSorted.Count > 0 ? culSorted[0].Key : "");

                var incs = new List<Incident>(Store.Incidents);
                if (Store.Current != null) incs.Add(Store.Current);
                I(sb, "incCount", incs.Count);
                var ib = new StringBuilder("[");
                foreach (var inc in incs.Skip(Math.Max(0, incs.Count - 50)))
                {
                    string dom = inc.Verdict; int best = -1;
                    foreach (var kv in inc.Mix) if (kv.Value > best) { best = kv.Value; dom = kv.Key; }
                    if (ib.Length > 1) ib.Append(',');
                    ib.Append("{\"start\":\"").Append(inc.Start.ToString("HH:mm:ss", Cfg.Inv))
                      .Append("\",\"sec\":").Append(inc.Open ? (int)(DateTime.Now - inc.Start).TotalSeconds : inc.Seconds)
                      .Append(",\"verdict\":\"").Append(U.Json(dom))
                      .Append("\",\"text\":\"").Append(U.Json(Verdicts.Text(dom)))
                      .Append("\",\"detail\":\"").Append(U.Json(inc.Detail))
                      .Append("\",\"sev\":").Append(inc.Sev)
                      .Append(",\"open\":").Append(inc.Open ? "true" : "false").Append('}');
                }
                Raw(sb, "incidents", ib.Append(']').ToString());

                // история для графиков
                int hn = Math.Min(240, rows.Count);
                var hist = rows.Skip(rows.Count - hn).ToList();
                Raw(sb, "hTcp", Arr(hist.Select(r => r.TcpMs)));
                Raw(sb, "hHttp", Arr(hist.Select(r => r.HttpMs)));
                Raw(sb, "hFail", Arr(hist.Select(r => (double?)Math.Round(100.0 * (3 - r.TcpOkN) / 3.0, 1))));
                Raw(sb, "hLabels", ArrS(hist.Select(r => r.Ts.ToString("HH:mm:ss", Cfg.Inv))));

                const int Bk = 200;
                var buckets = new int[Bk];
                for (int i = 0; i < Bk; i++) buckets[i] = -1;
                double span = Math.Max(1, (rows[rows.Count - 1].Ts - rows[0].Ts).TotalSeconds);
                foreach (var r in rows)
                {
                    int idx = (int)Math.Floor(((r.Ts - rows[0].Ts).TotalSeconds / span) * (Bk - 1));
                    if (idx < 0) idx = 0; if (idx >= Bk) idx = Bk - 1;
                    if (r.Sev > buckets[idx]) buckets[idx] = r.Sev;
                }
                var tl = new StringBuilder("[");
                for (int i = 0; i < Bk; i++) { if (i > 0) tl.Append(','); tl.Append(buckets[i]); }
                Raw(sb, "timeline", tl.Append(']').ToString());

                S(sb, "iface", last.Iface); S(sb, "ifaceType", last.IfaceType);
                S(sb, "localIp", last.LocalIp); S(sb, "gwIp", last.GwIp);
                B3(sb, "gwAlive", last.GwAlive); S(sb, "gwSrc", last.GwSrc);
                I(sb, "tcpOkN", last.TcpOkN); N(sb, "tcpMs", last.TcpMs);
                I(sb, "httpsOkN", last.HttpsOkN); I(sb, "httpsProbed", last.HttpsProbed);
                N(sb, "httpMs", last.HttpMs);
                B(sb, "dnsSys", last.DnsSysOk); B(sb, "dnsGw", last.DnsGwOk);
                B(sb, "dnsPub", last.DnsPubOk); B(sb, "resolver", last.ResolverOk);
                N(sb, "resolverMs", last.ResolverMs);
                S(sb, "egress", last.EgressIp); S(sb, "colo", last.Colo);
                B(sb, "vpnTunnel", last.VpnTunnel); S(sb, "vpnName", last.VpnName);
                S(sb, "exitIf", last.ExitIf); S(sb, "tunGw", last.TunGwIp); S(sb, "epIp", last.EpIp);
                Kv(sb, "physConns", last.PhysConns.HasValue ? last.PhysConns.Value.ToString(Cfg.Inv) : "", false);
                B(sb, "icmpTrust", last.IcmpTrusted);
                I(sb, "mtu", last.Mtu);
                S(sb, "wifiSsid", last.WifiSsid);
                Kv(sb, "wifiSignal", last.WifiSignal.HasValue ? last.WifiSignal.Value.ToString(Cfg.Inv) : "", false);
                S(sb, "hop2", last.Hop2Ip);
            }
            sb.Append('}');
            return sb.ToString();
        }

        // ─────────────────────────────────────────────────────────────────────
        public const string Page = @"<!doctype html><html lang='ru'><head><meta charset='utf-8'>
<meta name='viewport' content='width=device-width,initial-scale=1'>
<title>WTF NetWatch</title>
<style>
*{box-sizing:border-box;margin:0;padding:0}
:root{
  --bg:#0a0d12; --panel:#141920; --panel2:#1a2029; --line:#232b36;
  --tx:#c9d1d9; --dim:#8b949e; --br:#f0f6fc;
  --ok:#22c55e; --warn:#eab308; --part:#f97316; --bad:#dc2626; --soft:#f87171; --acc:#58a6ff;
}
body{background:var(--bg);color:var(--tx);font:14px/1.55 'Segoe UI',system-ui,-apple-system,sans-serif;
  background-image:radial-gradient(900px 500px at 15% -10%, rgba(88,166,255,.07), transparent 60%);}
.wrap{max-width:1240px;margin:0 auto;padding:20px 18px 70px}

header{display:flex;align-items:center;gap:14px;flex-wrap:wrap;margin-bottom:18px}
.logo{font-size:19px;font-weight:700;color:var(--br);letter-spacing:-.3px}
.logo span{color:var(--acc)}
.badge{display:inline-flex;align-items:center;gap:7px;font-size:12px;color:var(--dim);
  border:1px solid var(--line);background:var(--panel);border-radius:99px;padding:5px 12px}
.dot{width:8px;height:8px;border-radius:50%;background:#6e7681;flex:none}
.dot.on{background:var(--ok);animation:pulse 2s infinite}
@keyframes pulse{0%{box-shadow:0 0 0 0 rgba(34,197,94,.55)}70%{box-shadow:0 0 0 8px rgba(34,197,94,0)}100%{box-shadow:0 0 0 0 rgba(34,197,94,0)}}
a.badge{text-decoration:none}a.badge:hover{border-color:var(--acc);color:var(--acc)}

.hero{border-radius:16px;padding:22px 24px;margin-bottom:16px;position:relative;overflow:hidden;
  background:linear-gradient(135deg,#1b2431,#141920);border:1px solid var(--line)}
.hero::before{content:'';position:absolute;left:0;top:0;bottom:0;width:5px;background:var(--ok)}
.hero .code{font-size:11px;letter-spacing:.14em;text-transform:uppercase;color:var(--dim)}
.hero .big{font-size:27px;font-weight:700;color:var(--br);margin-top:6px;line-height:1.2}
.hero .det{color:#a9b3bd;margin-top:8px;font-size:13.5px}
.hero .fix{margin-top:12px;padding-top:11px;border-top:1px solid rgba(255,255,255,.07);color:var(--dim);font-size:12.5px}

.pulsecard{border:1px solid var(--line);background:var(--panel);border-radius:16px;padding:18px 20px;margin-bottom:16px}
.ph{display:flex;align-items:baseline;gap:12px;flex-wrap:wrap;margin-bottom:12px}
.ph .t{font-size:20px;font-weight:700;color:var(--ok)}
.ph .t.bad{color:var(--soft)}
.ph .s{color:var(--dim);font-size:12.5px}
.bars{display:flex;gap:1.5px;height:52px;align-items:flex-end}
.bars i{flex:1 1 0;min-width:1px;border-radius:2px 2px 0 0;transition:height .2s}
.bars i.u{height:36%;background:linear-gradient(180deg,#34d97a,#1e9e52)}
.bars i.d{height:100%;background:linear-gradient(180deg,#ff6b6b,#b91c1c)}
.scale{display:flex;justify-content:space-between;color:#5b6673;font-size:11px;margin-top:6px}

.kpis{display:grid;grid-template-columns:repeat(auto-fit,minmax(150px,1fr));gap:10px;margin-bottom:16px}
.kpi{background:var(--panel);border:1px solid var(--line);border-radius:12px;padding:13px 15px}
.kpi .k{font-size:10.5px;text-transform:uppercase;letter-spacing:.08em;color:var(--dim)}
.kpi .v{font-size:23px;font-weight:700;color:var(--br);margin-top:3px;line-height:1.15}
.kpi .v small{font-size:12px;font-weight:400;color:var(--dim)}

.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(255px,1fr));gap:11px;margin-bottom:16px}
.card{background:var(--panel);border:1px solid var(--line);border-radius:12px;padding:14px 16px}
.card .k{font-size:10.5px;text-transform:uppercase;letter-spacing:.08em;color:var(--dim)}
.card .v{font-size:17px;font-weight:600;color:var(--br);margin-top:4px;word-break:break-word}
.card .n{font-size:12px;color:#6e7681;margin-top:3px}
.ok{color:var(--ok)}.warn{color:var(--warn)}.bad{color:var(--soft)}.dim{color:#6e7681}

h2{font-size:12px;text-transform:uppercase;letter-spacing:.1em;color:var(--dim);margin:26px 0 11px;font-weight:600}
.charts{display:grid;grid-template-columns:repeat(auto-fit,minmax(380px,1fr));gap:12px}
.chart{background:var(--panel);border:1px solid var(--line);border-radius:12px;padding:14px 16px}
.chart .ct{font-size:11px;text-transform:uppercase;letter-spacing:.08em;color:var(--dim);margin-bottom:8px}
svg{width:100%;height:150px;display:block;overflow:visible}
.gl{stroke:var(--line);stroke-width:1}
.gt{fill:#4d5661;font-size:9px}
.lg{display:flex;gap:14px;flex-wrap:wrap;color:var(--dim);font-size:11.5px;margin-top:8px}
.lg i{display:inline-block;width:10px;height:10px;border-radius:3px;margin-right:5px;vertical-align:-1px}

.tl{display:flex;gap:1px;height:32px;border-radius:8px;overflow:hidden;background:var(--panel);border:1px solid var(--line);padding:3px}
.tl i{flex:1 1 0;min-width:0;border-radius:1px}

.tbl{overflow-x:auto;background:var(--panel);border:1px solid var(--line);border-radius:12px}
table{width:100%;border-collapse:collapse;font-size:13px}
th{text-align:left;color:var(--dim);font-weight:600;font-size:10.5px;text-transform:uppercase;
  letter-spacing:.07em;padding:11px 12px;border-bottom:1px solid var(--line)}
td{padding:10px 12px;border-bottom:1px solid #1b2027;vertical-align:top}
tr:last-child td{border-bottom:none}
tr:hover td{background:var(--panel2)}
.nw{white-space:nowrap}
.pill{display:inline-block;padding:2px 9px;border-radius:99px;font-size:11px;font-weight:700;color:#0a0d12;white-space:nowrap}
.bar{height:7px;border-radius:99px;background:#232b36;overflow:hidden;min-width:70px}
.bar i{display:block;height:100%;border-radius:99px}
.sub{font-size:12px;color:#6e7681;margin-top:2px}
.empty{padding:28px;text-align:center;color:var(--dim)}
code{background:#1c2129;padding:1px 6px;border-radius:5px;font-size:12px;color:#d2a8ff}
footer{margin-top:34px;padding-top:15px;border-top:1px solid var(--line);color:#48515c;font-size:11.5px}
@media(max-width:640px){.hero .big{font-size:21px}.wrap{padding:14px 12px 50px}}
</style></head><body><div class='wrap'>

<header>
  <div class='logo'>WTF <span>NetWatch</span></div>
  <div class='badge'><span class='dot' id='dot'></span><span id='live'>подключаюсь…</span></div>
  <div class='badge' id='clock'>--:--:--</div>
  <a class='badge' href='/report' target='_blank'>полный отчёт →</a>
</header>

<div id='body'></div>
<footer>Обновляется раз в секунду · <span id='meta'></span></footer>
</div>

<script>
const SEV=['#22c55e','#eab308','#f97316','#dc2626'];
const esc=s=>(s==null?'':String(s)).replace(/[&<>]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;'}[c]));
const dur=s=>{if(s==null)return '—';if(s<60)return s+' c';
  if(s<3600){const m=Math.floor(s/60),x=s%60;return x?m+' мин '+x+' c':m+' мин';}
  const h=Math.floor(s/3600),m=Math.floor((s%3600)/60);return m?h+' ч '+m+' мин':h+' ч';};
const ms=v=>v==null?'—':Math.round(v)+' мс';

// Простой линейный график на инлайновом SVG — без библиотек.
function chart(series,labels,unit,fixedMax){
  const W=600,H=150;
  let max=fixedMax||1;
  if(!fixedMax) series.forEach(s=>s.v.forEach(x=>{if(x!=null&&x>max)max=x;}));
  max=niceMax(max);
  let g='';
  for(let i=0;i<=4;i++){
    const y=H-H*i/4;
    g+=`<line class='gl' x1='0' y1='${y}' x2='${W}' y2='${y}'/>`;
    g+=`<text class='gt' x='2' y='${Math.max(9,y-3)}'>${fmtY(max*i/4,unit)}</text>`;
  }
  series.forEach(s=>{
    const n=s.v.length; if(n<2) return;
    let d='',started=false;
    for(let i=0;i<n;i++){
      if(s.v[i]==null){started=false;continue;}
      const x=W*i/(n-1), y=H-H*Math.min(s.v[i],max)/max;
      d+=(started?'L':'M')+x.toFixed(1)+','+y.toFixed(1)+' ';
      started=true;
    }
    if(s.fill){
      const first=s.v.findIndex(x=>x!=null);
      if(first>=0) g+=`<path d='${d}L${W},${H} L${W*first/(n-1)},${H} Z' fill='${s.c}' opacity='.13' stroke='none'/>`;
    }
    g+=`<path d='${d}' fill='none' stroke='${s.c}' stroke-width='1.8' stroke-linejoin='round' vector-effect='non-scaling-stroke'/>`;
  });
  const lg=series.map(s=>`<span><i style='background:${s.c}'></i>${esc(s.n)}</span>`).join('');
  const ax=labels&&labels.length>1
    ? `<div class='scale'><span>${labels[0]}</span><span>${labels[labels.length-1]}</span></div>`:'';
  return `<svg viewBox='0 0 ${W} ${H}' preserveAspectRatio='none'>${g}</svg>${ax}<div class='lg'>${lg}</div>`;
}
function niceMax(v){if(v<=0)return 1;const m=Math.pow(10,Math.floor(Math.log10(v)));
  for(const s of [1,2,2.5,5,10]) if(v<=s*m) return s*m; return 10*m;}
function fmtY(v,u){return u==='%'?Math.round(v)+'%':(v>=100?Math.round(v):Math.round(v*10)/10);}

function pulseCard(d){
  if(!d.pulseHave) return `<div class='pulsecard'><div class='ph'><span class='t'>Пульс</span><span class='s'>первая проба идёт…</span></div></div>`;
  const n=d.pulseStrip.length, up=n?(100*(n-d.stripDown)/n):0;
  const head = d.pulseUp===false
    ? `<span class='t bad'>СВЯЗИ НЕТ УЖЕ ${d.pulseDown||1} с</span>`
    : `<span class='t'>Связь есть</span><span class='s'>TLS-рукопожатие за ${d.pulseMs==null?'?':Math.round(d.pulseMs)} мс · джиттер ${d.jitter==null?'—':Math.round(d.jitter)+' мс'}</span>`;
  const bars=d.pulseStrip.map(v=>`<i class='${v?'u':'d'}'></i>`).join('');
  return `<div class='pulsecard'><div class='ph'>${head}
    <span class='s'>· за последние ${n} с связь была ${up.toFixed(1)}% времени</span></div>
    <div class='bars'>${bars}</div>
    <div class='scale'><span>−${n} с</span><span>сейчас</span></div></div>`;
}

function render(d){
  clock.textContent=d.now;
  meta.textContent=`версия ${d.version} · порт ${d.port}`;
  if(!d.ready){
    dot.className=d.pulseHave?'dot on':'dot';
    live.textContent=d.pulseHave?'пульс идёт':'запускается';
    body.innerHTML=pulseCard(d)+`<div class='card empty'>${esc(d.message)}</div>`;
    return;
  }
  dot.className=d.live?'dot on':'dot';
  live.textContent=d.live?'данные свежие':'сборщик молчит '+dur(d.age);

  let h='';
  h+=`<div class='hero' style='--ok:${SEV[d.sev]}'>
    <div class='code'>состояние на ${d.at} · ${esc(d.verdict)}</div>
    <div class='big'>${esc(d.verdictText)}</div>
    ${d.detail?`<div class='det'>${esc(d.detail)}</div>`:''}
    ${(d.sev>0&&d.fix)?`<div class='fix'>${esc(d.fix)}</div>`:''}</div>`;
  h+=pulseCard(d);

  h+=`<div class='kpis'>
    <div class='kpi'><div class='k'>Время в норме</div><div class='v'>${d.okPct}<small> %</small></div></div>
    <div class='kpi'><div class='k'>Инцидентов</div><div class='v'>${d.incCount}</div></div>
    <div class='kpi'><div class='k'>Проблем всего</div><div class='v' style='font-size:18px'>${dur(d.badSec)}</div></div>
    <div class='kpi'><div class='k'>Обрывы</div><div class='v' style='font-size:18px'>${esc(d.mtbf)}</div></div>
    <div class='kpi'><div class='k'>Тактов пульса</div><div class='v'>${d.pulseTicks}</div></div>
    <div class='kpi'><div class='k'>Без связи</div><div class='v' style='font-size:18px'>${dur(d.pulseDownTicks)}</div></div>
  </div>`;

  const t=[];
  t.push(['Роутер', d.gwAlive?`<span class='ok'>жив</span>`:`<span class='bad'>НЕ ОТВЕЧАЕТ</span>`, `${esc(d.gwIp)} · ${esc(d.gwSrc)}`]);
  t.push(['Интернет (TCP :443)', `<span class='${d.tcpOkN==3?'ok':(d.tcpOkN>0?'warn':'bad')}'>${d.tcpOkN}/3</span>`, 'отклик '+ms(d.tcpMs)]);
  t.push(['Сквозной обмен (HTTPS)', `<span class='${d.httpsOkN==d.httpsProbed?'ok':(d.httpsOkN>0?'warn':'bad')}'>${d.httpsOkN}/${d.httpsProbed}</span>`, 'запрос '+ms(d.httpMs)]);
  t.push(['DNS', d.resolver?`<span class='ok'>имена резолвятся</span>`:`<span class='bad'>НЕ РЕЗОЛВЯТСЯ</span>`,
    `система ${d.dnsSys?'+':'−'} · роутер ${d.dnsGw?'+':'−'} · 1.1.1.1 ${d.dnsPub?'+':'−'} · ${ms(d.resolverMs)}`]);
  t.push(['Внешний IP', esc(d.egress||'—'), d.colo?('точка входа '+esc(d.colo)):'']);
  t.push(['Туннель', d.vpnTunnel?`<span class='warn'>${esc(d.exitIf)}</span>`:`<span class='dim'>не используется</span>`,
    d.vpnTunnel?`шлюз ${esc(d.tunGw||'?')}${d.physConns!=null?' · соединений: '+d.physConns:''}`:'выход напрямую']);
  if(d.wifiSsid) t.push(['Wi-Fi', esc(d.wifiSsid), 'сигнал '+(d.wifiSignal==null?'?':d.wifiSignal+'%')]);
  t.push(['Пинг (ICMP)', d.icmpTrust?`<span class='ok'>честный</span>`:`<span class='dim'>врёт, не учитываю</span>`,
    d.icmpTrust?'метрика качества':'на ICMP отвечает туннель']);
  if(d.mtu) t.push(['MTU пути', d.mtu, d.mtu<1400?'маловат — возможны залипания':'в норме']);
  if(d.speed!=null) t.push(['Скорость', d.speed+' Мбит/с','последний замер']);
  h+=`<div class='grid'>`+t.map(x=>`<div class='card'><div class='k'>${x[0]}</div><div class='v'>${x[1]}</div><div class='n'>${x[2]}</div></div>`).join('')+`</div>`;

  h+=`<h2>Графики</h2><div class='charts'>
    <div class='chart'><div class='ct'>Отклик, мс</div>${chart([
      {n:'TCP :443',c:'#22c55e',v:d.hTcp,fill:true},{n:'HTTPS',c:'#a855f7',v:d.hHttp}],d.hLabels,'')}</div>
    <div class='chart'><div class='ct'>Пульс: задержка TLS, мс</div>${chart([
      {n:'рукопожатие',c:'#58a6ff',v:d.pulseMsHist,fill:true}],null,'')}</div>
    <div class='chart'><div class='ct'>Недоступность целей, %</div>${chart([
      {n:'недоступно',c:'#dc2626',v:d.hFail,fill:true}],d.hLabels,'%',100)}</div>
    <div class='chart'><div class='ct'>Лента наблюдения</div>
      <div class='tl'>${d.timeline.map(s=>`<i style='background:${s<0?'#232b36':SEV[s]}'></i>`).join('')}</div>
      <div class='scale'><span>${d.since}</span><span>${d.at}</span></div>
      <div class='lg'><span><i style='background:#22c55e'></i>норма</span><span><i style='background:#eab308'></i>деградация</span><span><i style='background:#f97316'></i>частичный отказ</span><span><i style='background:#dc2626'></i>обрыв</span></div>
    </div></div>`;

  if(d.byCulprit.length){
    const mx=Math.max(...d.byCulprit.map(c=>c.sec));
    h+=`<h2>Кто виноват</h2><div class='tbl'><table><tr><th style='width:34%'>виновник</th><th style='width:16%'>время</th><th></th></tr>`;
    d.byCulprit.forEach(c=>{h+=`<tr><td><span class='pill' style='background:${c.color}'>${esc(c.name)}</span></td>
      <td class='nw'>${dur(c.sec)}</td><td><div class='bar'><i style='width:${Math.round(100*c.sec/mx)}%;background:${c.color}'></i></div></td></tr>`;});
    h+=`</table></div>`;
  }

  if(d.sites&&d.sites.length){
    h+=`<h2>Доступность сайтов</h2><div class='tbl'><table>
      <tr><th>сайт</th><th class='nw'>итог</th><th class='nw'>DNS</th><th class='nw'>соединение</th><th class='nw'>TLS</th><th class='nw'>ответ</th><th class='nw'>IP</th></tr>`;
    d.sites.forEach(s=>{h+=`<tr><td>${esc(s.url)}</td>
      <td class='nw ${s.ok?'ok':'bad'}'>${s.ok?'OK '+s.status:esc(s.stage)}</td>
      <td class='nw'>${ms(s.dns)}</td><td class='nw'>${ms(s.conn)}</td><td class='nw'>${ms(s.tls)}</td>
      <td class='nw'>${ms(s.resp)}</td><td class='nw dim'>${esc(s.ip)}</td></tr>`;
      if(!s.ok&&s.error) h+=`<tr><td colspan='7' class='sub'>${esc(s.error)}</td></tr>`;});
    h+=`</table></div>`;
  }

  h+=`<h2>Инциденты</h2>`;
  if(d.incidents.length){
    h+=`<div class='tbl'><table><tr><th class='nw'>начало</th><th class='nw'>длилось</th><th>диагноз</th></tr>`;
    d.incidents.slice().reverse().forEach(i=>{
      h+=`<tr><td class='nw'>${i.start}${i.open?` <span class='bad'>● идёт</span>`:''}</td>
        <td class='nw'>${dur(i.sec)}</td>
        <td><span class='pill' style='background:${SEV[i.sev]}'>${esc(i.verdict)}</span> ${esc(i.text)}
        ${i.detail?`<div class='sub'>${esc(i.detail)}</div>`:''}</td></tr>`;});
    h+=`</table></div>`;
  } else h+=`<div class='card empty'>Пока ни одного обрыва. Оставь вкладку открытой — если инет ляжет, он появится здесь.</div>`;

  body.innerHTML=h;
}

const $=id=>document.getElementById(id);
const dot=$('dot'),live=$('live'),clock=$('clock'),body=$('body'),meta=$('meta');
async function tick(){
  try{ render(await (await fetch('/api/state',{cache:'no-store'})).json()); }
  catch(e){ dot.className='dot'; live.textContent='нет связи с программой'; }
}
tick(); setInterval(tick,1000);
</script></body></html>";
    }
}
