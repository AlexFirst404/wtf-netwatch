using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace WtfNetWatch.Ui
{
    public partial class MainWindow
    {
        // Keep the actual controls alive. The second timer updates the duration
        // text only; an expanded card keeps its focus, selection and scroll.
        readonly ObservableCollection<Control> incidentItems = new();
        readonly Dictionary<string, IncidentCard> incidentCards = new(StringComparer.Ordinal);
        Control incidentEmpty, incidentMore;
        int incidentVisibleLimit = 60;
        bool incidentListInitialized;

        sealed class IncidentCard
        {
            public string Id;
            public int Revision = -1;
            public Incident Data;
            public Border Root, Pill;
            public TextBlock Time, Status, Title, Summary, Count, Notice;
            public Expander Expander;
            public SelectableTextBlock Details;
            public Button Copy, Export;
        }

        void RefreshIncidents()
        {
            List<Incident> incidents;
            int totalCount;
            double downSeconds;
            string mtbf;
            lock (Store.Lock)
            {
                totalCount = Store.Incidents.Count + (Store.Current != null ? 1 : 0);
                incidents = new List<Incident>(Math.Min(totalCount, incidentVisibleLimit));
                if (Store.Current != null) incidents.Add(Store.Current.Copy());
                for (int index = Store.Incidents.Count - 1; index >= 0 && incidents.Count < incidentVisibleLimit; index--)
                    incidents.Add(Store.Incidents[index].Copy());
                downSeconds = Store.PulseDownSeconds;
                mtbf = Store.Mtbf();
            }
            IncSummary.Text = "За сеанс: " + totalCount + " · без связи " + Dur((int)downSeconds) + " · " + mtbf;
            if (!incidentListInitialized)
            {
                incidentListInitialized = true;
                IncList.ItemsSource = incidentItems;
                incidentEmpty = Cls(new TextBlock
                {
                    Text = "Инцидентов пока нет. При ухудшении связи здесь сохранятся состояние до сбоя, результаты проверок и подтверждение восстановления.",
                    Margin = new Thickness(20), TextWrapping = TextWrapping.Wrap
                }, "muted");
                var more = new Button { Content = "Показать ещё 60", Margin = new Thickness(16), HorizontalAlignment = HorizontalAlignment.Left };
                more.Click += (_, _) => { incidentVisibleLimit += 60; RefreshIncidents(); };
                incidentMore = more;
            }
            var visible = incidents;
            var ids = visible.Select(incident => incident.Id).ToHashSet(StringComparer.Ordinal);
            foreach (string removed in incidentCards.Keys.Where(id => !ids.Contains(id)).ToArray())
            {
                incidentItems.Remove(incidentCards[removed].Root);
                incidentCards.Remove(removed);
            }
            if (visible.Count == 0)
            {
                if (!incidentItems.Contains(incidentEmpty)) incidentItems.Add(incidentEmpty);
            }
            else incidentItems.Remove(incidentEmpty);
            for (int index = 0; index < visible.Count; index++)
            {
                var incident = visible[index];
                if (!incidentCards.TryGetValue(incident.Id, out var card))
                {
                    card = MakeIncidentCard(incident.Id);
                    incidentCards.Add(incident.Id, card);
                    incidentItems.Insert(index, card.Root);
                }
                card.Data = incident;
                int seconds = incident.Open ? Math.Max(0, (int)(DateTime.Now - incident.Start).TotalSeconds) : incident.Seconds;
                card.Time.Text = incident.Start.ToString("dd.MM.yyyy HH:mm:ss", Inv) + " · " + Dur(seconds);
                if (card.Revision == incident.Revision) continue;
                card.Revision = incident.Revision;
                string code = incident.Verdict;
                if (incident.Open && incident.Latest != null) code = incident.Latest.Code;
                card.Title.Text = code + " · " + (incident.Latest?.Code == code ? incident.Latest.Title : Verdicts.Text(code));
                card.Status.Text = IncidentDetails.Outcome(incident);
                card.Pill.Bind(Border.BackgroundProperty, new DynamicResourceExtension(incident.Open
                    ? incident.Sev >= 3 ? "Bad" : incident.Sev == 2 ? "Part" : "Warn"
                    : incident.Outcome == "recovered" ? "Ok" : "SurfaceHi"));
                card.Status.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(
                    incident.Open || incident.Outcome == "recovered" ? "Bg" : "TextBright"));
                card.Summary.Text = incident.Detail.Length > 320 ? incident.Detail[..320] + "…" : incident.Detail;
                card.Count.Text = (incident.SampleCount > 0 ? incident.SampleCount + " проблемных проверок" : "Прежняя запись")
                    + (incident.Latest != null ? " · последняя " + incident.Latest.At.ToString("HH:mm:ss", Inv) : "");
                card.Expander.Header = "Контекст, проверки и хронология";
                if (card.Expander.IsExpanded) card.Details.Text = IncidentDetails.Text(incident);
                AutomationProperties.SetName(card.Root, card.Title.Text + ". " + card.Status.Text);
            }
            if (totalCount > visible.Count)
            {
                if (!incidentItems.Contains(incidentMore)) incidentItems.Add(incidentMore);
            }
            else incidentItems.Remove(incidentMore);
        }

        IncidentCard MakeIncidentCard(string id)
        {
            var card = new IncidentCard
            {
                Id = id,
                Time = Cls(new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap }, "muted"),
                Status = new TextBlock { FontSize = 11, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                Title = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                Summary = Cls(new TextBlock { TextWrapping = TextWrapping.Wrap }, "muted"),
                Count = Cls(new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap }, "faint"),
                Notice = Cls(new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false }, "muted"),
                Details = Cls(new SelectableTextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 6) }, "mono"),
                Copy = new Button { Content = "Копировать", Margin = new Thickness(0, 0, 8, 6) },
                Export = new Button { Content = "Сохранить TXT", Margin = new Thickness(0, 0, 0, 6) }
            };
            card.Pill = new Border { CornerRadius = new CornerRadius(7), Padding = new Thickness(8, 4),
                Margin = new Thickness(0, 0, 0, 5), HorizontalAlignment = HorizontalAlignment.Left, Child = card.Status };
            card.Status.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Bg"));
            var actions = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
            actions.Children.Add(card.Copy);
            actions.Children.Add(card.Export);
            var expanded = new StackPanel { Spacing = 6 };
            expanded.Children.Add(card.Details);
            expanded.Children.Add(actions);
            expanded.Children.Add(card.Notice);
            card.Expander = new Expander
            {
                Header = "Контекст, проверки и хронология", Content = expanded,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch
            };
            card.Expander.PropertyChanged += (_, change) =>
            {
                if (change.Property == Expander.IsExpandedProperty && card.Expander.IsExpanded && card.Data != null)
                    card.Details.Text = IncidentDetails.Text(card.Data);
            };
            card.Copy.Click += async (_, _) =>
            {
                if (card.Data == null) return;
                try
                {
                    if (Clipboard == null) throw new InvalidOperationException();
                    await Clipboard.SetTextAsync(IncidentDetails.Text(card.Data));
                    card.Notice.Text = "Подробности скопированы.";
                }
                catch { card.Notice.Text = "Буфер обмена недоступен. Можно выделить текст или сохранить TXT."; }
                card.Notice.IsVisible = true;
            };
            card.Export.Click += async (_, _) =>
            {
                if (card.Data == null) return;
                string text = IncidentDetails.Text(card.Data);
                string name = "incident_" + card.Data.Start.ToString("yyyyMMdd_HHmmss", Inv) + "_" + card.Id[..8] + ".txt";
                card.Export.IsEnabled = false;
                try
                {
                    string path = Path.Combine(Store.DiagDir(), name);
                    await Task.Run(() => { Directory.CreateDirectory(Store.DiagDir()); File.WriteAllText(path, text, new UTF8Encoding(false)); });
                    card.Notice.Text = "Сохранено: " + path;
                }
                catch (Exception ex) { card.Notice.Text = "Не удалось сохранить подробности: " + ex.Message; }
                finally { card.Export.IsEnabled = true; card.Notice.IsVisible = true; }
            };
            var content = new StackPanel { Spacing = 7 };
            content.Children.Add(card.Time);
            content.Children.Add(card.Pill);
            content.Children.Add(card.Title);
            content.Children.Add(card.Summary);
            content.Children.Add(card.Count);
            content.Children.Add(card.Expander);
            card.Root = Cls(new Border { Child = content }, "row");
            return card;
        }

        void OnOpenIncidentArchive(object sender, RoutedEventArgs e)
        {
            try { Directory.CreateDirectory(Cfg.LogDir); App.OpenFolder(Cfg.LogDir); }
            catch (Exception ex) { Toast.Show("Папка журналов недоступна", ex.Message, 2); }
        }
    }
}
