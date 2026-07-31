// Главное окно. Слева навигация, справа страница.
// TabControl не используем намеренно: он почти не поддаётся тёмной теме,
// а своя навигация из кнопок и панелей выглядит и красится как надо.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace WtfNetWatch
{
    class MainForm : Form
    {
        Panel nav, content;
        readonly List<Button> navButtons = new List<Button>();
        Panel pageOverview, pageCharts, pageIncidents, pageChecks, pageSettings;
        System.Windows.Forms.Timer timer;
        bool reallyClose;
        int lastSev = -1;
        bool lastPulseUp = true;

        // ── Обзор
        Panel banner; Label bannerCode, bannerText, bannerDetail, bannerFix;
        PulseStrip pulseStrip; Label pulseTitle, pulseSub;
        FlowLayoutPanel tiles;
        Timeline timeline; Label timelineFrom, timelineTo;
        Label statLine;

        // ── Графики
        LineChart chLatency, chLoss, chPulse, chExtra;
        ComboBox rangeBox;

        // ── Инциденты
        ListView incList; Label incSummary;

        // ── Проверки
        ListView siteList; TextBox urlBox; TextBox toolOut; Label toolStatus;

        // ── Настройки
        CheckBox cbAutostart, cbTray, cbCloseTray, cbStartMin, cbNotifyOut, cbNotifyRec, cbSound, cbWeb, cbSpeed, cbSites;
        NumericUpDown nPort, nPulse, nFull, nSpeedMin, nSiteMin, nKeepDays;
        TextBox sitesBox;
        Label settingsHint;

        public MainForm()
        {
            Text = "WTF NetWatch " + App.Version;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1080, 720);
            MinimumSize = new Size(900, 620);
            BackColor = Skin.Bg;
            ForeColor = Skin.Text;
            Font = new Font("Segoe UI", 9f);
            Icon = App.MakeIcon(0);
            DoubleBuffered = true;

            BuildNav();
            content = new Panel { Dock = DockStyle.Fill, BackColor = Skin.Bg, Padding = new Padding(18, 16, 18, 16) };
            Controls.Add(content);
            Controls.Add(nav);

            pageOverview = BuildOverview();
            pageCharts = BuildCharts();
            pageIncidents = BuildIncidents();
            pageChecks = BuildChecks();
            pageSettings = BuildSettings();
            foreach (var p in new[] { pageOverview, pageCharts, pageIncidents, pageChecks, pageSettings })
            { p.Visible = false; content.Controls.Add(p); }
            Show(0);

            timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += delegate { RefreshUi(); };
            timer.Start();

            Resize += delegate
            {
                if (WindowState == FormWindowState.Minimized && App.Cfg2.MinimizeToTray)
                { Hide(); ShowInTaskbar = false; }
            };
            FormClosing += OnClosing;
            Load += delegate { RefreshUi(); };
        }

        // Второй запуск программы шлёт это сообщение — поднимаем окно.
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == App.WM_SHOWWTF) { ShowFromTray(); return; }
            base.WndProc(ref m);
        }

        void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (!reallyClose && App.Cfg2.CloseToTray && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide(); ShowInTaskbar = false;
                try { App.Tray.ShowBalloonTip(2500, "WTF NetWatch", "Программа свёрнута в трей и продолжает следить за сетью.", ToolTipIcon.Info); }
                catch { }
            }
        }

        public void ReallyClose() { reallyClose = true; Close(); }

        public void ShowFromTray()
        {
            Show(); ShowInTaskbar = true;
            WindowState = FormWindowState.Normal;
            Activate(); BringToFront();
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Навигация
        // ─────────────────────────────────────────────────────────────────────
        void BuildNav()
        {
            nav = new Panel { Dock = DockStyle.Left, Width = 186, BackColor = Skin.Panel, Padding = new Padding(0, 14, 0, 0) };
            var title = new Label
            {
                Text = "  WTF NetWatch",
                Dock = DockStyle.Top, Height = 40,
                ForeColor = Skin.TextBright,
                Font = new Font("Segoe UI", 12f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft
            };
            var sub = new Label
            {
                Text = "  какого хуя ложится инет",
                Dock = DockStyle.Top, Height = 22,
                ForeColor = Skin.TextDim, Font = new Font("Segoe UI", 8f),
                TextAlign = ContentAlignment.MiddleLeft
            };
            string[] names = { "Обзор", "Графики", "Инциденты", "Проверки", "Настройки" };
            var host = new Panel { Dock = DockStyle.Top, Height = names.Length * 42 + 12, Padding = new Padding(0, 10, 0, 0) };
            for (int i = names.Length - 1; i >= 0; i--)
            {
                int idx = i;
                var b = new Button
                {
                    Text = "   " + names[i],
                    Dock = DockStyle.Top, Height = 40,
                    FlatStyle = FlatStyle.Flat,
                    TextAlign = ContentAlignment.MiddleLeft,
                    ForeColor = Skin.TextDim,
                    BackColor = Skin.Panel,
                    Font = new Font("Segoe UI", 10f),
                    Cursor = Cursors.Hand
                };
                b.FlatAppearance.BorderSize = 0;
                b.FlatAppearance.MouseOverBackColor = Skin.Border;
                b.Click += delegate { Show(idx); };
                host.Controls.Add(b);
                navButtons.Insert(0, b);
            }
            var footer = new Label
            {
                Text = "  v" + App.Version,
                Dock = DockStyle.Bottom, Height = 26,
                ForeColor = Color.FromArgb(90, 100, 110), Font = new Font("Segoe UI", 8f),
                TextAlign = ContentAlignment.MiddleLeft
            };
            var webLink = new LinkLabel
            {
                Text = "  открыть в браузере",
                Dock = DockStyle.Bottom, Height = 26,
                LinkColor = Skin.Accent, ActiveLinkColor = Skin.Accent,
                Font = new Font("Segoe UI", 8.5f),
                TextAlign = ContentAlignment.MiddleLeft
            };
            webLink.Click += delegate { App.OpenUrl("http://localhost:" + Web.BoundPort + "/"); };
            nav.Controls.Add(host);
            nav.Controls.Add(sub);
            nav.Controls.Add(title);
            nav.Controls.Add(footer);
            nav.Controls.Add(webLink);
        }

        void Show(int index)
        {
            var pages = new[] { pageOverview, pageCharts, pageIncidents, pageChecks, pageSettings };
            for (int i = 0; i < pages.Length; i++)
            {
                if (pages[i] != null) pages[i].Visible = (i == index);
                navButtons[i].ForeColor = i == index ? Skin.TextBright : Skin.TextDim;
                navButtons[i].BackColor = i == index ? Skin.Border : Skin.Panel;
            }
            if (index == 1) RefreshCharts();
            if (index == 2) RefreshIncidents();
            if (index == 3) RefreshSites();
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Общие элементы
        // ─────────────────────────────────────────────────────────────────────
        static Label Lbl(string text, float size, FontStyle style, Color color)
        {
            return new Label { Text = text, AutoSize = true, Font = new Font("Segoe UI", size, style), ForeColor = color };
        }
        static Button Btn(string text, int width)
        {
            var b = new Button
            {
                Text = text, Width = width, Height = 30,
                FlatStyle = FlatStyle.Flat, BackColor = Skin.Border, ForeColor = Skin.Text,
                Font = new Font("Segoe UI", 9f), Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderColor = Color.FromArgb(60, 70, 80);
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(48, 56, 66);
            return b;
        }
        static Panel Card()
        {
            return new Panel { BackColor = Skin.Panel, Padding = new Padding(14, 12, 14, 12) };
        }
        static ListView MakeList()
        {
            var lv = new ListView
            {
                View = View.Details, FullRowSelect = true, GridLines = false,
                BackColor = Skin.Panel, ForeColor = Skin.Text, BorderStyle = BorderStyle.None,
                OwnerDraw = true, Font = new Font("Segoe UI", 9f), HeaderStyle = ColumnHeaderStyle.Nonclickable
            };
            lv.DrawColumnHeader += delegate(object s, DrawListViewColumnHeaderEventArgs e)
            {
                using (var b = new SolidBrush(Skin.Panel)) e.Graphics.FillRectangle(b, e.Bounds);
                using (var p = new Pen(Skin.Border)) e.Graphics.DrawLine(p, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                using (var b = new SolidBrush(Skin.TextDim))
                using (var f = new Font("Segoe UI", 8f, FontStyle.Bold))
                    e.Graphics.DrawString(e.Header.Text.ToUpperInvariant(), f, b, e.Bounds.Left + 6, e.Bounds.Top + 6);
            };
            lv.DrawSubItem += delegate(object s, DrawListViewSubItemEventArgs e)
            {
                Color bg = e.Item.Selected ? Color.FromArgb(30, 41, 59) : Skin.Panel;
                using (var b = new SolidBrush(bg)) e.Graphics.FillRectangle(b, e.Bounds);
                Color fg = e.SubItem.ForeColor == Color.Empty ? Skin.Text : e.SubItem.ForeColor;
                if (e.ColumnIndex == 0 && e.Item.ForeColor != Color.Empty) fg = e.Item.ForeColor;
                TextRenderer.DrawText(e.Graphics, e.SubItem.Text, lv.Font,
                    new Rectangle(e.Bounds.X + 6, e.Bounds.Y + 4, e.Bounds.Width - 8, e.Bounds.Height - 4),
                    fg, TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            };
            lv.DrawItem += delegate { };
            return lv;
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Страница «Обзор»
        // ─────────────────────────────────────────────────────────────────────
        Panel BuildOverview()
        {
            var p = new Panel { Dock = DockStyle.Fill, AutoScroll = true };

            banner = Card();
            banner.Dock = DockStyle.Top; banner.Height = 108;
            bannerCode = Lbl("", 8f, FontStyle.Bold, Skin.TextDim); bannerCode.Location = new Point(16, 12);
            bannerText = Lbl("запускается…", 16f, FontStyle.Bold, Skin.TextBright); bannerText.Location = new Point(16, 30);
            bannerDetail = Lbl("", 9f, FontStyle.Regular, Color.FromArgb(169, 179, 189)); bannerDetail.Location = new Point(16, 62);
            bannerFix = Lbl("", 8.5f, FontStyle.Regular, Skin.TextDim); bannerFix.Location = new Point(16, 82);
            bannerFix.MaximumSize = new Size(760, 0);
            banner.Controls.AddRange(new Control[] { bannerCode, bannerText, bannerDetail, bannerFix });

            var pulseCard = Card(); pulseCard.Dock = DockStyle.Top; pulseCard.Height = 118; pulseCard.Padding = new Padding(14, 10, 14, 10);
            pulseTitle = Lbl("Пульс", 12f, FontStyle.Bold, Skin.TextBright); pulseTitle.Location = new Point(16, 10);
            pulseSub = Lbl("", 8.5f, FontStyle.Regular, Skin.TextDim); pulseSub.Location = new Point(16, 34);
            pulseStrip = new PulseStrip { Location = new Point(16, 56), Height = 46 };
            pulseCard.Controls.AddRange(new Control[] { pulseTitle, pulseSub, pulseStrip });
            pulseCard.Resize += delegate { pulseStrip.Width = Math.Max(100, pulseCard.Width - 32); };

            tiles = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 190, AutoScroll = false, Padding = new Padding(0, 8, 0, 0) };

            var tlCard = Card(); tlCard.Dock = DockStyle.Top; tlCard.Height = 84;
            var tlTitle = Lbl("ЛЕНТА НАБЛЮДЕНИЯ", 8f, FontStyle.Bold, Skin.TextDim); tlTitle.Location = new Point(16, 8);
            timeline = new Timeline { Location = new Point(16, 26), Height = 26 };
            timelineFrom = Lbl("", 8f, FontStyle.Regular, Skin.TextDim); timelineFrom.Location = new Point(16, 56);
            timelineTo = Lbl("", 8f, FontStyle.Regular, Skin.TextDim);
            tlCard.Controls.AddRange(new Control[] { tlTitle, timeline, timelineFrom, timelineTo });
            tlCard.Resize += delegate
            {
                timeline.Width = Math.Max(100, tlCard.Width - 32);
                timelineTo.Location = new Point(tlCard.Width - 16 - timelineTo.Width, 56);
            };

            statLine = Lbl("", 9f, FontStyle.Regular, Skin.TextDim);
            statLine.Dock = DockStyle.Top; statLine.AutoSize = false; statLine.Height = 34;
            statLine.TextAlign = ContentAlignment.MiddleLeft; statLine.Padding = new Padding(2, 0, 0, 0);

            p.Controls.Add(statLine);
            p.Controls.Add(Spacer(10));
            p.Controls.Add(tlCard);
            p.Controls.Add(Spacer(10));
            p.Controls.Add(tiles);
            p.Controls.Add(Spacer(10));
            p.Controls.Add(pulseCard);
            p.Controls.Add(Spacer(10));
            p.Controls.Add(banner);
            return p;
        }

        static Panel Spacer(int h) { return new Panel { Dock = DockStyle.Top, Height = h, BackColor = Color.Transparent }; }

        Panel MakeTile(string key, string value, string note, Color valueColor)
        {
            var c = new Panel { Width = 246, Height = 82, BackColor = Skin.Panel, Margin = new Padding(0, 0, 10, 10) };
            var k = Lbl(key.ToUpperInvariant(), 7.5f, FontStyle.Bold, Skin.TextDim); k.Location = new Point(12, 10);
            var v = Lbl(value, 12f, FontStyle.Bold, valueColor); v.Location = new Point(12, 26);
            var n = Lbl(note, 8f, FontStyle.Regular, Color.FromArgb(110, 118, 129)); n.Location = new Point(12, 52);
            n.MaximumSize = new Size(226, 26);
            c.Controls.AddRange(new Control[] { k, v, n });
            return c;
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Страница «Графики»
        // ─────────────────────────────────────────────────────────────────────
        Panel BuildCharts()
        {
            var p = new Panel { Dock = DockStyle.Fill };
            var top = new Panel { Dock = DockStyle.Top, Height = 38 };
            var l = Lbl("Период:", 9f, FontStyle.Regular, Skin.TextDim); l.Location = new Point(2, 9);
            rangeBox = new ComboBox
            {
                Location = new Point(60, 5), Width = 190, DropDownStyle = ComboBoxStyle.DropDownList,
                FlatStyle = FlatStyle.Flat, BackColor = Skin.Border, ForeColor = Skin.Text
            };
            rangeBox.Items.AddRange(new object[] { "последние 5 минут", "последние 30 минут", "последние 2 часа", "всё наблюдение" });
            rangeBox.SelectedIndex = 1;
            rangeBox.SelectedIndexChanged += delegate { RefreshCharts(); };
            var refreshBtn = Btn("Обновить", 100); refreshBtn.Location = new Point(262, 4);
            refreshBtn.Click += delegate { RefreshCharts(); };
            top.Controls.AddRange(new Control[] { l, rangeBox, refreshBtn });

            var grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, BackColor = Skin.Bg
            };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));

            chLatency = new LineChart { Dock = DockStyle.Fill, Title = "Отклик, мс", Margin = new Padding(0, 0, 6, 6) };
            chPulse = new LineChart { Dock = DockStyle.Fill, Title = "Пульс: задержка TLS, мс", Margin = new Padding(6, 0, 0, 6) };
            chLoss = new LineChart { Dock = DockStyle.Fill, Title = "Недоступность и потери, %", YUnit = "%", YMaxFixed = 100, Margin = new Padding(0, 6, 6, 0) };
            chExtra = new LineChart { Dock = DockStyle.Fill, Title = "Сигнал Wi-Fi / скорость", YUnit = "%", Margin = new Padding(6, 6, 0, 0) };
            grid.Controls.Add(chLatency, 0, 0);
            grid.Controls.Add(chPulse, 1, 0);
            grid.Controls.Add(chLoss, 0, 1);
            grid.Controls.Add(chExtra, 1, 1);

            p.Controls.Add(grid);
            p.Controls.Add(top);
            return p;
        }

        int RangeMinutes()
        {
            switch (rangeBox.SelectedIndex)
            {
                case 0: return 5;
                case 1: return 30;
                case 2: return 120;
                default: return 0;
            }
        }

        void RefreshCharts()
        {
            if (chLatency == null) return;
            int mins = RangeMinutes();
            List<Sample> rows;
            List<PulseTick> pulse;
            List<KeyValuePair<DateTime, double>> speed;
            lock (Store.Lock)
            {
                DateTime from = mins > 0 ? DateTime.Now.AddMinutes(-mins) : DateTime.MinValue;
                rows = Store.Rows.Where(r => r.Ts >= from).ToList();
                pulse = Store.Pulse.Where(x => x.Ts >= from).ToList();
                speed = Store.Speed.Where(x => x.Key >= from).ToList();
            }

            // отклик
            var sTcp = new Series("TCP :443", Skin.Green);
            var sHttp = new Series("HTTPS", Skin.Purple);
            var sGw = new Series("роутер (ICMP)", Skin.Blue);
            bool anyGw = false;
            foreach (var r in rows)
            {
                sTcp.Values.Add(r.TcpMs);
                sHttp.Values.Add(r.HttpMs);
                if (r.IcmpTrusted && r.GwRtt.HasValue) { sGw.Values.Add(r.GwRtt); anyGw = true; }
                else sGw.Values.Add(null);
            }
            chLatency.Data = anyGw ? new List<Series> { sTcp, sHttp, sGw } : new List<Series> { sTcp, sHttp };
            chLatency.XLabels = rows.Select(r => r.Ts.ToString("HH:mm:ss", Cfg.Inv)).ToList();
            chLatency.Invalidate();

            // пульс
            var sp = new Series("TLS-рукопожатие", Skin.Accent); sp.Fill = true;
            var step = Math.Max(1, pulse.Count / 900);
            var plabels = new List<string>();
            for (int i = 0; i < pulse.Count; i += step)
            {
                sp.Values.Add(pulse[i].Up ? pulse[i].Ms : null);
                plabels.Add(pulse[i].Ts.ToString("HH:mm:ss", Cfg.Inv));
            }
            chPulse.Data = new List<Series> { sp };
            chPulse.XLabels = plabels;
            chPulse.Invalidate();

            // недоступность
            var sFail = new Series("целей недоступно, %", Skin.Red); sFail.Fill = true;
            var sLoss = new Series("потери пакетов, %", Skin.Orange);
            bool anyLoss = false;
            foreach (var r in rows)
            {
                sFail.Values.Add(Math.Round(100.0 * (3 - r.TcpOkN) / 3.0, 1));
                if (r.IcmpTrusted) { sLoss.Values.Add(r.InetLoss); anyLoss = true; } else sLoss.Values.Add(null);
            }
            chLoss.Data = anyLoss ? new List<Series> { sFail, sLoss } : new List<Series> { sFail };
            chLoss.XLabels = chLatency.XLabels;
            chLoss.Invalidate();

            // Wi-Fi или скорость
            var wifi = new Series("сигнал Wi-Fi, %", Skin.Yellow); wifi.Fill = true;
            bool anyWifi = false;
            foreach (var r in rows)
            {
                if (r.WifiSignal.HasValue) { wifi.Values.Add(r.WifiSignal.Value); anyWifi = true; }
                else wifi.Values.Add(null);
            }
            if (anyWifi)
            {
                chExtra.Title = "Сигнал Wi-Fi, %"; chExtra.YUnit = "%"; chExtra.YMaxFixed = 100;
                chExtra.Data = new List<Series> { wifi };
                chExtra.XLabels = chLatency.XLabels;
            }
            else if (speed.Count > 0)
            {
                var sSpeed = new Series("скорость, Мбит/с", Skin.Green); sSpeed.Fill = true;
                foreach (var kv in speed) sSpeed.Values.Add(kv.Value);
                chExtra.Title = "Скорость скачивания, Мбит/с"; chExtra.YUnit = ""; chExtra.YMaxFixed = null;
                chExtra.Data = new List<Series> { sSpeed };
                chExtra.XLabels = speed.Select(k => k.Key.ToString("HH:mm", Cfg.Inv)).ToList();
            }
            else
            {
                chExtra.Title = "Сигнал Wi-Fi / скорость";
                chExtra.Data = new List<Series>();
                chExtra.XLabels = new List<string>();
            }
            chExtra.Invalidate();
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Страница «Инциденты»
        // ─────────────────────────────────────────────────────────────────────
        Panel BuildIncidents()
        {
            var p = new Panel { Dock = DockStyle.Fill };
            var top = new Panel { Dock = DockStyle.Top, Height = 40 };
            incSummary = Lbl("", 9f, FontStyle.Regular, Skin.TextDim); incSummary.Location = new Point(2, 10);
            var openDiag = Btn("Открыть папку diag", 170);
            openDiag.Click += delegate
            {
                try { Process.Start("explorer.exe", "\"" + Path.Combine(Cfg.LogDir, "diag") + "\""); } catch { }
            };
            top.Resize += delegate { openDiag.Location = new Point(Math.Max(200, top.Width - 176), 5); };
            top.Controls.AddRange(new Control[] { incSummary, openDiag });

            incList = MakeList();
            incList.Dock = DockStyle.Fill;
            incList.Columns.Add("Начало", 130);
            incList.Columns.Add("Длилось", 100);
            incList.Columns.Add("Код", 165);
            incList.Columns.Add("Что это", 300);
            incList.Columns.Add("Подробности", 380);

            p.Controls.Add(incList);
            p.Controls.Add(top);
            return p;
        }

        void RefreshIncidents()
        {
            if (incList == null) return;
            List<Incident> incs;
            int pt, pd;
            lock (Store.Lock)
            {
                incs = new List<Incident>(Store.Incidents);
                if (Store.Current != null) incs.Add(Store.Current);
                pt = Store.PulseTicks; pd = Store.PulseDownTicks;
            }
            incSummary.Text = string.Format(Cfg.Inv,
                "инцидентов: {0} · без связи всего: {1} · частота обрывов: {2}",
                incs.Count, FmtDur(pd * Cfg.PulseSeconds), Store.Mtbf());

            incList.BeginUpdate();
            incList.Items.Clear();
            for (int i = incs.Count - 1; i >= 0; i--)
            {
                var inc = incs[i];
                string dom = inc.Verdict; int best = -1;
                foreach (var kv in inc.Mix) if (kv.Value > best) { best = kv.Value; dom = kv.Key; }
                int sec = inc.Open ? (int)(DateTime.Now - inc.Start).TotalSeconds : inc.Seconds;
                var it = new ListViewItem(inc.Start.ToString("dd.MM HH:mm:ss", Cfg.Inv));
                it.ForeColor = Skin.Sev(inc.Sev);
                it.SubItems.Add(FmtDur(sec) + (inc.Open ? "  ● идёт" : ""));
                it.SubItems.Add(dom);
                it.SubItems.Add(Verdicts.Text(dom));
                it.SubItems.Add(inc.Detail);
                incList.Items.Add(it);
            }
            incList.EndUpdate();
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Страница «Проверки»
        // ─────────────────────────────────────────────────────────────────────
        Panel BuildChecks()
        {
            var p = new Panel { Dock = DockStyle.Fill };

            var sitesHeader = new Panel { Dock = DockStyle.Top, Height = 34 };
            var sh = Lbl("ДОСТУПНОСТЬ САЙТОВ", 8f, FontStyle.Bold, Skin.TextDim); sh.Location = new Point(2, 10);
            var checkNow = Btn("Проверить все", 130);
            checkNow.Click += delegate { RunAsync("Проверяю сайты…", delegate { Collector.CheckAllSites(); }); };
            sitesHeader.Resize += delegate { checkNow.Location = new Point(Math.Max(160, sitesHeader.Width - 136), 2); };
            sitesHeader.Controls.AddRange(new Control[] { sh, checkNow });

            siteList = MakeList();
            siteList.Dock = DockStyle.Top; siteList.Height = 190;
            siteList.Columns.Add("Сайт", 250);
            siteList.Columns.Add("Итог", 190);
            siteList.Columns.Add("DNS", 80);
            siteList.Columns.Add("Соединение", 100);
            siteList.Columns.Add("TLS", 80);
            siteList.Columns.Add("Ответ", 90);
            siteList.Columns.Add("IP", 140);

            var toolsHeader = new Panel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(0, 12, 0, 0) };
            var th = Lbl("ИНСТРУМЕНТЫ", 8f, FontStyle.Bold, Skin.TextDim); th.Location = new Point(2, 16);
            toolsHeader.Controls.Add(th);

            var bar = new Panel { Dock = DockStyle.Top, Height = 44 };
            urlBox = new TextBox
            {
                Location = new Point(2, 8), Width = 300, BackColor = Skin.Panel, ForeColor = Skin.Text,
                BorderStyle = BorderStyle.FixedSingle, Font = new Font("Segoe UI", 9.5f), Text = "https://"
            };
            var bCheck = Btn("Проверить сайт", 130); bCheck.Location = new Point(310, 6);
            bCheck.Click += delegate
            {
                string u = urlBox.Text.Trim();
                if (u.Length < 4) return;
                RunAsync("Проверяю " + u + " …", delegate
                {
                    var r = Tools.CheckSite(u, 10000);
                    SetToolOut(FormatSite(r));
                });
            };
            var bTrace = Btn("Трассировка", 120); bTrace.Location = new Point(448, 6);
            bTrace.Click += delegate
            {
                string t = urlBox.Text.Trim();
                if (t.StartsWith("http")) { try { t = new Uri(t).Host; } catch { } }
                if (t.Length < 3 || t == "https://") t = "1.1.1.1";
                string target = t;
                RunAsync("Трассировка до " + target + " …", delegate { SetToolOut(Tools.TraceText(target, 15)); });
            };
            var bSpeed = Btn("Замер скорости", 130); bSpeed.Location = new Point(576, 6);
            bSpeed.Click += delegate
            {
                RunAsync("Качаю тестовый файл…", delegate
                {
                    var m = Tools.DownloadMbps(6000000, 30000);
                    if (m.HasValue)
                    {
                        lock (Store.Lock)
                        {
                            Store.LastSpeed = m;
                            Store.Speed.Add(new KeyValuePair<DateTime, double>(DateTime.Now, m.Value));
                        }
                        SetToolOut("Скорость скачивания: " + m.Value.ToString("0.##", Cfg.Inv) + " Мбит/с\r\n\r\n" +
                                   "Замер через speed.cloudflare.com, файл 6 МБ.\r\n" +
                                   "Если идёт через VPN — это скорость туннеля, а не канала провайдера.");
                    }
                    else SetToolOut("Замер не удался — скачать файл не получилось.");
                });
            };
            var bDiag = Btn("Собрать диагностику", 170); bDiag.Location = new Point(714, 6);
            bDiag.Click += delegate
            {
                RunAsync("Собираю диагностику…", delegate
                {
                    string f = Tools.ExportDiagnostics();
                    SetToolOut("Готово. Файл со всей диагностикой:\r\n\r\n" + f +
                               "\r\n\r\nИменно его показывают техподдержке провайдера: там трассировки,\r\n" +
                               "маршруты, состояние адаптеров и список всех обрывов за сеанс.");
                    try { Process.Start("explorer.exe", "/select,\"" + f + "\""); } catch { }
                });
            };
            bar.Controls.AddRange(new Control[] { urlBox, bCheck, bTrace, bSpeed, bDiag });

            toolStatus = Lbl("", 8.5f, FontStyle.Regular, Skin.Accent);
            toolStatus.Dock = DockStyle.Top; toolStatus.AutoSize = false; toolStatus.Height = 22;
            toolStatus.TextAlign = ContentAlignment.MiddleLeft;

            toolOut = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both,
                WordWrap = false, BackColor = Skin.Panel, ForeColor = Skin.Text,
                BorderStyle = BorderStyle.FixedSingle, Font = new Font("Consolas", 9f)
            };

            p.Controls.Add(toolOut);
            p.Controls.Add(toolStatus);
            p.Controls.Add(bar);
            p.Controls.Add(toolsHeader);
            p.Controls.Add(siteList);
            p.Controls.Add(sitesHeader);
            return p;
        }

        void RunAsync(string status, Action work)
        {
            toolStatus.Text = "  " + status;
            var th = new Thread(delegate ()
            {
                try { work(); }
                catch (Exception ex) { SetToolOut("Ошибка: " + ex.Message); }
                try { BeginInvoke((Action)delegate { toolStatus.Text = ""; RefreshSites(); }); } catch { }
            });
            th.IsBackground = true; th.Start();
        }

        void SetToolOut(string text)
        {
            try { BeginInvoke((Action)delegate { toolOut.Text = text; }); }
            catch { }
        }

        static string FormatSite(SiteResult r)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Проверка: " + r.Url);
            sb.AppendLine("Время:    " + r.At.ToString("HH:mm:ss", Cfg.Inv));
            sb.AppendLine();
            sb.AppendLine(r.Ok ? "РЕЗУЛЬТАТ: доступен, код " + r.Status : "РЕЗУЛЬТАТ: НЕДОСТУПЕН — " + r.Summary());
            sb.AppendLine();
            sb.AppendLine("Разбор по этапам:");
            sb.AppendLine("  имя -> IP (DNS) : " + Ms(r.DnsMs) + (r.Ip != "" ? "   -> " + r.Ip : ""));
            sb.AppendLine("  соединение TCP  : " + Ms(r.ConnectMs));
            sb.AppendLine("  рукопожатие TLS : " + Ms(r.TlsMs));
            sb.AppendLine("  ответ сервера   : " + Ms(r.TtfbMs));
            sb.AppendLine("  ─────────────────────────");
            sb.AppendLine("  всего           : " + Ms(r.TotalMs));
            sb.AppendLine();
            if (!r.Ok)
                sb.AppendLine("Этап, на котором всё сломалось: " + r.Stage + "\r\n" + r.Error);
            else
                sb.AppendLine("Если сайт открывается медленно — смотри, какой этап занял больше всего.\r\n" +
                              "Долгий DNS — проблема резолвера. Долгое соединение или TLS — канал или VPN.");
            return sb.ToString();
        }
        static string Ms(double? v) { return v.HasValue ? ((int)v.Value).ToString(Cfg.Inv) + " мс" : "—"; }

        void RefreshSites()
        {
            if (siteList == null) return;
            List<SiteResult> res;
            lock (Store.Lock) { res = Store.Sites.Values.OrderBy(x => x.Url).ToList(); }
            siteList.BeginUpdate();
            siteList.Items.Clear();
            foreach (var r in res)
            {
                var it = new ListViewItem(r.Url);
                it.ForeColor = r.Ok ? Skin.Green : Skin.RedSoft;
                it.SubItems.Add(r.Ok ? "OK " + r.Status : r.Stage + ": " + Trim(r.Error, 28));
                it.SubItems.Add(Ms(r.DnsMs));
                it.SubItems.Add(Ms(r.ConnectMs));
                it.SubItems.Add(Ms(r.TlsMs));
                it.SubItems.Add(Ms(r.TtfbMs));
                it.SubItems.Add(r.Ip);
                siteList.Items.Add(it);
            }
            if (res.Count == 0)
            {
                var it = new ListViewItem("(проверка ещё не выполнялась)");
                it.ForeColor = Skin.TextDim;
                siteList.Items.Add(it);
            }
            siteList.EndUpdate();
        }
        static string Trim(string s, int n) { if (s == null) return ""; return s.Length <= n ? s : s.Substring(0, n) + "…"; }

        // ─────────────────────────────────────────────────────────────────────
        //  Страница «Настройки»
        // ─────────────────────────────────────────────────────────────────────
        Panel BuildSettings()
        {
            var p = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            int y = 4;

            Func<string, int> header = delegate(string t)
            {
                var l = Lbl(t.ToUpperInvariant(), 8f, FontStyle.Bold, Skin.TextDim);
                l.Location = new Point(2, y); p.Controls.Add(l); y += 24; return 0;
            };
            Func<string, string, bool, CheckBox> check = delegate(string t, string hint, bool val)
            {
                var cb = new CheckBox
                {
                    Text = t, Checked = val, AutoSize = false, Width = 640, Height = 22,
                    ForeColor = Skin.Text, Font = new Font("Segoe UI", 9.5f), Location = new Point(4, y)
                };
                p.Controls.Add(cb); y += 22;
                if (hint != "")
                {
                    var h = Lbl(hint, 8f, FontStyle.Regular, Color.FromArgb(110, 118, 129));
                    h.Location = new Point(22, y); h.MaximumSize = new Size(700, 0);
                    p.Controls.Add(h); y += Math.Max(16, h.PreferredHeight) + 4;
                }
                else y += 4;
                return cb;
            };
            Func<string, int, int, int, int, NumericUpDown> num = delegate(string t, int val, int min, int max, int width)
            {
                var l = Lbl(t, 9f, FontStyle.Regular, Skin.Text);
                l.Location = new Point(4, y + 4); p.Controls.Add(l);
                var n = new NumericUpDown
                {
                    Minimum = min, Maximum = max, Value = Math.Min(Math.Max(val, min), max),
                    Location = new Point(300, y), Width = width,
                    BackColor = Skin.Panel, ForeColor = Skin.Text, BorderStyle = BorderStyle.FixedSingle
                };
                p.Controls.Add(n); y += 30;
                return n;
            };

            header("Запуск");
            cbAutostart = check("Запускать при входе в Windows", "Программа поднимется сама и свернётся в трей.", App.IsAutostartOn());
            cbStartMin = check("Стартовать свёрнутой", "", App.Cfg2.StartMinimized);

            header("Окно");
            cbTray = check("Сворачивать в трей вместо панели задач", "", App.Cfg2.MinimizeToTray);
            cbCloseTray = check("По крестику сворачивать, а не выходить", "Выйти совсем — правой кнопкой по значку в трее.", App.Cfg2.CloseToTray);

            header("Уведомления");
            cbNotifyOut = check("Показывать всплывающее при обрыве", "", App.Cfg2.NotifyOnOutage);
            cbNotifyRec = check("Показывать, когда связь вернулась", "", App.Cfg2.NotifyOnRecover);
            cbSound = check("Звук при обрыве", "", App.Cfg2.SoundOnOutage);

            header("Опрос");
            nPulse = num("Пульс, раз в N секунд", App.Cfg2.PulseSeconds, 1, 60, 90);
            nFull = num("Полный набор проб, раз в N секунд", App.Cfg2.FullSeconds, 5, 600, 90);
            var hint1 = Lbl("Пульс — быстрая проверка «жив ли интернет». Полный набор проб выносит вердикт,\nкто виноват; он же запускается сразу, как только пульс меняется.",
                8f, FontStyle.Regular, Color.FromArgb(110, 118, 129));
            hint1.Location = new Point(4, y); p.Controls.Add(hint1); y += 34;

            header("Веб-панель");
            cbWeb = check("Включить локальную веб-панель", "Смотреть можно и с телефона в той же сети — по адресу компьютера.", App.Cfg2.WebEnabled);
            nPort = num("Порт", App.Cfg2.Port, 1024, 65500, 90);

            header("Проверка сайтов");
            cbSites = check("Периодически проверять список сайтов", "", App.Cfg2.SiteCheckEnabled);
            nSiteMin = num("Как часто, минут", App.Cfg2.SiteCheckMinutes, 1, 1440, 90);
            var sl = Lbl("Список (по одному в строке):", 9f, FontStyle.Regular, Skin.Text);
            sl.Location = new Point(4, y); p.Controls.Add(sl); y += 20;
            sitesBox = new TextBox
            {
                Multiline = true, ScrollBars = ScrollBars.Vertical, Location = new Point(4, y),
                Width = 460, Height = 76, BackColor = Skin.Panel, ForeColor = Skin.Text,
                BorderStyle = BorderStyle.FixedSingle, Font = new Font("Segoe UI", 9f),
                Text = string.Join("\r\n", App.Cfg2.Sites.ToArray())
            };
            p.Controls.Add(sitesBox); y += 84;

            header("Скорость");
            cbSpeed = check("Периодически мерить скорость", "Качает ~4 МБ за замер. По умолчанию выключено, чтобы не тратить трафик.", App.Cfg2.SpeedTestEnabled);
            nSpeedMin = num("Как часто, минут", App.Cfg2.SpeedTestMinutes, 5, 1440, 90);

            header("Логи");
            nKeepDays = num("Хранить дней (0 — вечно)", App.Cfg2.LogKeepDays, 0, 365, 90);
            var openLogs = Btn("Открыть папку с логами", 200);
            openLogs.Location = new Point(4, y); y += 38;
            openLogs.Click += delegate { try { Process.Start("explorer.exe", "\"" + Cfg.LogDir + "\""); } catch { } };
            p.Controls.Add(openLogs);

            var save = Btn("Сохранить настройки", 200);
            save.Location = new Point(4, y + 6);
            save.BackColor = Color.FromArgb(28, 68, 44);
            save.Click += delegate { SaveSettings(); };
            p.Controls.Add(save);

            settingsHint = Lbl("", 9f, FontStyle.Regular, Skin.Green);
            settingsHint.Location = new Point(214, y + 12);
            p.Controls.Add(settingsHint);
            y += 50;

            return p;
        }

        void SaveSettings()
        {
            var s = App.Cfg2;
            bool portChanged = s.Port != (int)nPort.Value;
            bool webChanged = s.WebEnabled != cbWeb.Checked;

            s.StartMinimized = cbStartMin.Checked;
            s.MinimizeToTray = cbTray.Checked;
            s.CloseToTray = cbCloseTray.Checked;
            s.NotifyOnOutage = cbNotifyOut.Checked;
            s.NotifyOnRecover = cbNotifyRec.Checked;
            s.SoundOnOutage = cbSound.Checked;
            s.PulseSeconds = (int)nPulse.Value;
            s.FullSeconds = (int)nFull.Value;
            s.WebEnabled = cbWeb.Checked;
            s.Port = (int)nPort.Value;
            s.SiteCheckEnabled = cbSites.Checked;
            s.SiteCheckMinutes = (int)nSiteMin.Value;
            s.SpeedTestEnabled = cbSpeed.Checked;
            s.SpeedTestMinutes = (int)nSpeedMin.Value;
            s.LogKeepDays = (int)nKeepDays.Value;
            s.Sites = sitesBox.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                                   .Select(x => x.Trim()).Where(x => x.Length > 3).ToList();
            s.Save();
            s.ApplyToCfg();
            App.SetAutostart(App.ExePath(), cbAutostart.Checked);

            string msg = "Сохранено.";
            if (portChanged || webChanged)
            {
                Web.Stop();
                if (s.WebEnabled && Web.Start(s.Port)) msg += " Веб-панель: порт " + Web.BoundPort + ".";
                else if (s.WebEnabled) msg += " Порт занять не удалось.";
                else msg += " Веб-панель выключена.";
            }
            settingsHint.Text = msg;
            var t = new System.Windows.Forms.Timer { Interval = 4000 };
            t.Tick += delegate { settingsHint.Text = ""; t.Stop(); t.Dispose(); };
            t.Start();
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Обновление данных на экране
        // ─────────────────────────────────────────────────────────────────────
        static string FmtDur(int sec)
        {
            if (sec < 60) return sec + " c";
            if (sec < 3600) { int m = sec / 60, x = sec % 60; return x > 0 ? m + " мин " + x + " c" : m + " мин"; }
            int h = sec / 3600, mm = (sec % 3600) / 60;
            return mm > 0 ? h + " ч " + mm + " мин" : h + " ч";
        }

        void RefreshUi()
        {
            Sample last = null;
            int total, okN = 0, badSec = 0, incCount, pulseTicks, pulseDown, downFor = 0;
            bool pulseUp = true; double? pulseMs = null, jitter;
            var strip = new List<bool>();
            var tl = new List<int>();
            string since = "", at = "";
            lock (Store.Lock)
            {
                total = Store.Rows.Count;
                if (total > 0) { last = Store.Rows[total - 1]; since = Store.Rows[0].Ts.ToString("HH:mm:ss", Cfg.Inv); at = last.Ts.ToString("HH:mm:ss", Cfg.Inv); }
                foreach (var r in Store.Rows)
                {
                    if (r.Sev == 0) { okN++; continue; }
                    if (r.Verdict != "GAP") badSec += Cfg.FullSeconds;
                }
                incCount = Store.Incidents.Count + (Store.Current != null ? 1 : 0);
                pulseTicks = Store.PulseTicks; pulseDown = Store.PulseDownTicks;
                jitter = Store.PulseJitter();
                int take = Math.Min(160, Store.Pulse.Count);
                for (int i = Store.Pulse.Count - take; i < Store.Pulse.Count; i++) strip.Add(Store.Pulse[i].Up);
                if (Store.Pulse.Count > 0)
                {
                    var lp = Store.Pulse[Store.Pulse.Count - 1];
                    pulseUp = lp.Up; pulseMs = lp.Ms;
                    if (!lp.Up) for (int i = Store.Pulse.Count - 1; i >= 0 && !Store.Pulse[i].Up; i--) downFor++;
                }
                // лента дня
                if (total > 1)
                {
                    const int B = 200;
                    var buckets = new int[B];
                    for (int i = 0; i < B; i++) buckets[i] = -1;
                    double span = Math.Max(1, (Store.Rows[total - 1].Ts - Store.Rows[0].Ts).TotalSeconds);
                    foreach (var r in Store.Rows)
                    {
                        int idx = (int)Math.Floor(((r.Ts - Store.Rows[0].Ts).TotalSeconds / span) * (B - 1));
                        if (idx < 0) idx = 0; if (idx >= B) idx = B - 1;
                        if (r.Sev > buckets[idx]) buckets[idx] = r.Sev;
                    }
                    tl.AddRange(buckets);
                }
            }

            // трей и уведомления
            int sev = last != null ? last.Sev : 0;
            if (!pulseUp) sev = 3;
            if (sev != lastSev)
            {
                lastSev = sev;
                try { App.Tray.Icon = App.MakeIcon(sev); Icon = App.MakeIcon(sev); } catch { }
            }
            try
            {
                App.Tray.Text = ("WTF NetWatch — " + (pulseUp ? (last != null ? Verdicts.Text(last.Verdict) : "работает")
                                                              : "СВЯЗИ НЕТ " + downFor + " с"));
                if (App.Tray.Text.Length > 62) App.Tray.Text = App.Tray.Text.Substring(0, 62);
            }
            catch { }
            if (pulseUp != lastPulseUp)
            {
                if (!pulseUp && App.Cfg2.NotifyOnOutage)
                {
                    try { App.Tray.ShowBalloonTip(4000, "Интернет пропал", last != null ? Verdicts.Text(last.Verdict) : "сквозной обмен не проходит", ToolTipIcon.Error); } catch { }
                    if (App.Cfg2.SoundOnOutage) { try { System.Media.SystemSounds.Exclamation.Play(); } catch { } }
                }
                else if (pulseUp && App.Cfg2.NotifyOnRecover && lastPulseUp == false)
                {
                    try { App.Tray.ShowBalloonTip(3000, "Связь вернулась", "Интернет снова работает.", ToolTipIcon.Info); } catch { }
                }
                lastPulseUp = pulseUp;
            }

            if (!pageOverview.Visible) { if (pageIncidents.Visible) RefreshIncidents(); return; }

            // баннер
            if (last != null)
            {
                bannerCode.Text = "СОСТОЯНИЕ НА " + at + " · " + last.Verdict;
                bannerText.Text = Verdicts.Text(last.Verdict);
                bannerText.ForeColor = Skin.Sev(last.Sev);
                bannerDetail.Text = last.Detail;
                bannerFix.Text = last.Sev > 0 ? Verdicts.Fix(last.Verdict) : "";
                banner.BackColor = Skin.Panel;
            }
            else
            {
                bannerCode.Text = "ЗАПУСК";
                bannerText.Text = "первый полный замер идёт…";
                bannerText.ForeColor = Skin.TextDim;
            }

            // пульс
            pulseStrip.Values = strip;
            pulseStrip.Invalidate();
            if (!pulseUp)
            {
                pulseTitle.Text = "СВЯЗИ НЕТ УЖЕ " + downFor + " с";
                pulseTitle.ForeColor = Skin.RedSoft;
            }
            else
            {
                pulseTitle.Text = "Связь есть";
                pulseTitle.ForeColor = Skin.Green;
            }
            int stripDown = strip.Count(x => !x);
            pulseSub.Text = string.Format(Cfg.Inv,
                "TLS-рукопожатие за {0} мс · джиттер {1} · за последние {2} с связь была {3}% времени",
                pulseMs.HasValue ? ((int)pulseMs.Value).ToString(Cfg.Inv) : "—",
                jitter.HasValue ? ((int)jitter.Value) + " мс" : "—",
                strip.Count,
                strip.Count > 0 ? Math.Round(100.0 * (strip.Count - stripDown) / strip.Count, 1).ToString("0.#", Cfg.Inv) : "—");

            // плитки
            tiles.SuspendLayout();
            tiles.Controls.Clear();
            if (last != null)
            {
                tiles.Controls.Add(MakeTile("Роутер", last.GwAlive.HasValue && last.GwAlive.Value ? "жив" : "НЕ ОТВЕЧАЕТ",
                    last.GwIp + " · проверка: " + last.GwSrc,
                    last.GwAlive.HasValue && last.GwAlive.Value ? Skin.Green : Skin.RedSoft));
                tiles.Controls.Add(MakeTile("Интернет (TCP :443)", last.TcpOkN + "/3",
                    "отклик " + (last.TcpMs.HasValue ? (int)last.TcpMs.Value + " мс" : "—"),
                    last.TcpOkN == 3 ? Skin.Green : (last.TcpOkN > 0 ? Skin.Yellow : Skin.RedSoft)));
                tiles.Controls.Add(MakeTile("Сквозной обмен (HTTPS)", last.HttpsOkN + "/" + last.HttpsProbed,
                    "запрос " + (last.HttpMs.HasValue ? (int)last.HttpMs.Value + " мс" : "—"),
                    last.HttpsOkN == last.HttpsProbed ? Skin.Green : (last.HttpsOkN > 0 ? Skin.Yellow : Skin.RedSoft)));
                tiles.Controls.Add(MakeTile("DNS", last.ResolverOk ? "имена резолвятся" : "НЕ РЕЗОЛВЯТСЯ",
                    "система " + (last.DnsSysOk ? "+" : "−") + " · роутер " + (last.DnsGwOk ? "+" : "−") +
                    " · 1.1.1.1 " + (last.DnsPubOk ? "+" : "−"),
                    last.ResolverOk ? Skin.Green : Skin.RedSoft));
                tiles.Controls.Add(MakeTile("Внешний IP", last.EgressIp == "" ? "—" : last.EgressIp,
                    last.Colo != "" ? "точка входа " + last.Colo : "", Skin.Text));
                tiles.Controls.Add(MakeTile("Туннель", last.VpnTunnel ? last.ExitIf : "не используется",
                    last.VpnTunnel ? "шлюз " + (last.TunGwIp == "" ? "?" : last.TunGwIp) +
                        (last.PhysConns.HasValue ? " · соединений: " + last.PhysConns.Value : "")
                        : "выход напрямую",
                    last.VpnTunnel ? Skin.Yellow : Skin.TextDim));
                if (last.WifiSsid != "")
                    tiles.Controls.Add(MakeTile("Wi-Fi", last.WifiSsid,
                        "сигнал " + (last.WifiSignal.HasValue ? last.WifiSignal.Value + "%" : "?"),
                        last.WifiSignal.HasValue && last.WifiSignal.Value >= 60 ? Skin.Green
                            : (last.WifiSignal.HasValue && last.WifiSignal.Value >= 35 ? Skin.Yellow : Skin.RedSoft)));
                tiles.Controls.Add(MakeTile("Пинг (ICMP)", last.IcmpTrusted ? "честный" : "врёт, не учитываю",
                    last.IcmpTrusted ? "метрика качества" : "на ICMP отвечает туннель",
                    last.IcmpTrusted ? Skin.Green : Skin.TextDim));
                if (Store.LastSpeed.HasValue)
                    tiles.Controls.Add(MakeTile("Скорость", Store.LastSpeed.Value.ToString("0.##", Cfg.Inv) + " Мбит/с", "последний замер", Skin.Text));
            }
            tiles.ResumeLayout();

            // лента и статистика
            timeline.Values = tl; timeline.Invalidate();
            timelineFrom.Text = since; timelineTo.Text = at;
            timelineTo.Location = new Point(Math.Max(200, timeline.Parent.Width - 16 - timelineTo.PreferredWidth), 56);

            statLine.Text = string.Format(Cfg.Inv,
                "норма {0}%   ·   проблем {1}   ·   инцидентов {2}   ·   пульс: {3} тактов, без связи {4}   ·   обрывы {5}",
                total > 0 ? Math.Round(100.0 * okN / total, 1).ToString("0.#", Cfg.Inv) : "—",
                FmtDur(badSec), incCount, pulseTicks, FmtDur(pulseDown * Cfg.PulseSeconds), Store.Mtbf());
        }
    }
}
