using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace WtfNetWatch.Ui
{
    public partial class MainWindow
    {
        const int StabilityPlotPoints = 600;
        const int CustomStabilityDuration = 3;
        const int ContinuousStability = 4;
        StabilityResult checkedStability;
        bool stabilityIcmp;

        void OnStabilityLengthChanged(object sender, SelectionChangedEventArgs e)
        {
            if (StabCustomLength != null && sender is ComboBox length)
                StabCustomLength.IsVisible = length.SelectedIndex == CustomStabilityDuration;
        }

        static string StabilityElapsed(long milliseconds)
        {
            var elapsed = TimeSpan.FromMilliseconds(milliseconds);
            return elapsed.ToString(elapsed.TotalDays >= 1 ? @"d\.hh\:mm\:ss" : @"hh\:mm\:ss", Inv);
        }

        void OnStability(object sender, RoutedEventArgs e)
        {
            if (toolRunning) { TryBeginTool(BtnStab, ""); return; }
            string target = ToolTarget();
            if (target == null) return;

            var selection = StabCount.SelectedIndex;
            long? seconds = null;
            if (selection == CustomStabilityDuration)
            {
                if (StabMinutes.Value is not decimal minutes || minutes < 0.02m || minutes > 525600m)
                {
                    StabAdvice.Text = "Укажите длительность от 0,02 до 525 600 минут.";
                    StabAdvice.IsVisible = true;
                    StabMinutes.Focus();
                    return;
                }
                seconds = (long)Math.Round(minutes * 60, MidpointRounding.AwayFromZero);
            }
            int count = selection switch { 1 => 60, 2 => 150, _ => 30 };
            bool continuous = selection == ContinuousStability;
            bool autoIcmp;
            lock (Store.Lock) autoIcmp = Store.Rows.Count > 0 && Store.Rows[^1].IcmpTrusted;
            bool icmp = StabMode.SelectedIndex switch { 1 => false, 2 => true, _ => autoIcmp };
            string method = icmp ? "ICMP" : "HTTPS";
            string status = $"Стабильность · {target} · {method}";
            if (!TryBeginTool(BtnStab, status)) return;
            SetToolCaption(BtnStab, "cross", "Остановить");

            checkedStability = null;
            StabProgress.IsVisible = StabProgress.IsIndeterminate = true;
            StabProgress.Value = 0;
            StabVerdict.IsVisible = true;
            StabVerdict.Text = "Проверка: " + target;
            StabVerdict.ClearValue(TextBlock.ForegroundProperty);
            StabAdvice.IsVisible = false;
            StabStats.Children.Clear();
            StabChart.IsVisible = false;

            var recent = new Queue<(long Number, double? Ms)>();
            StabilityResult result = null;
            RunTool(() => result = Tools2.Stability(target, count, seconds, continuous, icmp, update =>
                PostTool(() =>
                {
                    if (recent.Count == StabilityPlotPoints) recent.Dequeue();
                    recent.Enqueue((update.Sent, update.Ms));
                    DrawStabilityChart(recent);

                    string elapsed = StabilityElapsed(update.ElapsedMs);
                    string probes = update.Total > 0 ? $"{update.Sent}/{update.Total} проб" : $"{update.Sent} проб";
                    string duration = seconds is long limit ? elapsed + "/" + StabilityElapsed(limit * 1000) : elapsed;
                    StabProgress.IsIndeterminate = ToolProgress.IsIndeterminate = !update.Fraction.HasValue;
                    StabProgress.Value = ToolProgress.Value = Math.Clamp(update.Fraction ?? 0, 0, 1);
                    SetToolStatus($"{status} · {probes} · {duration}");
                    StabVerdict.Text = $"{method} · {probes} · {duration}";
                    double loss = update.Sent > 0 ? 100.0 * (update.Sent - update.Received) / update.Sent : 0;
                    StabAdvice.Text = $"Успешных проб {update.Received} · {loss.ToString("0.#", Inv)}% не прошли";
                    StabAdvice.IsVisible = true;
                }), () => toolCancelRequested), error =>
            {
                StabProgress.IsVisible = false;
                if (result == null)
                {
                    StabVerdict.Text = toolCancelRequested ? "Проверка остановлена" : "Проверка не завершена";
                    StabAdvice.Text = toolCancelRequested ? "Проверка остановлена до получения результатов." : error;
                    StabAdvice.IsVisible = true;
                    return;
                }

                checkedStability = result;
                stabilityIcmp = icmp;
                toolCancelRequested = result.Cancelled;
                StabVerdict.Text = result.Verdict;
                StabAdvice.Text = $"{target} · {result.Method} · {StabilityElapsed(result.ElapsedMs)} · " +
                    $"{result.Received}/{result.Sent} успешных проб. {result.Advice}" +
                    (string.IsNullOrWhiteSpace(result.Details) ? "" : " " + result.Details);
                StabAdvice.IsVisible = true;
                DrawStabilityDetails(result, icmp);
                SetToolResult(result.Verdict + "\n" + StabAdvice.Text + "\n\n"
                    + "Без ответа · " + (result.Sent > 0 ? result.LossPct.ToString("0.#", Inv) + "%" : "—") + "\n"
                    + "Минимум / среднее / 95% / максимум · "
                    + (result.Received > 0 ? Ms(result.Min) + " / " + Ms(result.Avg) + " / " + Ms(result.P95) + " / " + Ms(result.Max) : "не измерено"));
            });
        }

        void DrawStabilityChart(IEnumerable<(long Number, double? Ms)> values)
        {
            var series = new Ser("отклик, мс", Palette.Accent, true);
            var labels = new List<string>();
            foreach (var (number, ms) in values)
            {
                series.Values.Add(ms);
                labels.Add("Проба " + number.ToString(Inv));
            }
            StabChart.Update(new List<Ser> { series }, labels);
            StabChart.IsVisible = series.Values.Count > 0;
        }

        void DrawStabilityDetails(StabilityResult res, bool icmp)
        {
            StabVerdict.Foreground = new SolidColorBrush(res.Cancelled || res.Sent == 0 ? Palette.Muted :
                res.Verdict.StartsWith("СТАБИЛЬНО", StringComparison.Ordinal) ? Palette.Ok :
                res.Verdict.StartsWith("ОТКЛИК", StringComparison.Ordinal) ? Palette.Warn : Palette.Bad);
            DrawStabilityChart(res.Samples.Select((ms, index) => (res.SampleStart + index, ms)));
            StabStats.Children.Clear();
            foreach (var stat in new[]
            {
                MiniStat("минимум", res.Received > 0 ? Ms(res.Min) : "—", Palette.Ok),
                MiniStat("среднее", res.Received > 0 ? Ms(res.Avg) : "—", Palette.Text),
                MiniStat("95-й перцентиль", res.Received > 0 ? Ms(res.P95) : "—", Palette.Warn),
                MiniStat("максимум", res.Received > 0 ? Ms(res.Max) : "—", Palette.Part),
                MiniStat("джиттер", res.JitterKnown ? Ms(res.Jitter) : "—", Palette.Text),
                MiniStat(icmp ? "без ответа ICMP" : "неуспешные пробы",
                    res.Sent > 0 ? res.LossPct.ToString("0.#", Inv) + "%" : "—", res.LossPct > 0 ? Palette.Bad : Palette.Text)
            }) StabStats.Children.Add(stat);
        }
    }
}
