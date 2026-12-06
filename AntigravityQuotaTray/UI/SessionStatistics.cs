using System.Windows.Documents;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Automation;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;

namespace AntigravityQuotaTray.UI;

public partial class SessionPopupWindow
{
    private StatisticsView? _statistics;
    private Window? _dashboard;
    internal bool StatisticsOpen => _dashboard != null;

    private void ToggleStatistics(object sender, RoutedEventArgs e)
    {
        if (_dashboard != null) { _dashboard.Activate(); return; }
        var view = _statistics = new StatisticsView(_provider == AiProvider.Antigravity || !_providers.Codex ? Pool.Gemini : Pool.Codex);
        var window = _dashboard = new Window
        {
            Title = (string)StatsButton.ToolTip,
            Background = StatisticsView.Ink,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Left = Left + ActualWidth / 2,
            Top = Top + ActualHeight / 2,
            Width = 64,
            Height = 64,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Content = new Viewbox { Child = view, Stretch = Stretch.Uniform }
        };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/AntigravityQuotaTray;component/UI/PopupChrome.xaml", UriKind.Relative) });
        view.Back = window.Close;
        window.PreviewKeyDown += (_, args) => { if (args.Key == System.Windows.Input.Key.Escape) window.Close(); };
        window.Closed += (_, _) =>
        {
            _statistics = null; _dashboard = null;
            if (!_closing && !Dispatcher.HasShutdownStarted) { Show(); Activate(); }
        };
        HeaderActionsToggle.IsChecked = false;
        UpdateStatistics();
        Hide();
        window.Show();
        window.WindowState = WindowState.Maximized;
    }

    private void UpdateStatistics()
    {
        StatsButton.ToolTip = Polish ? "Statystyki zużycia" : "Usage statistics";
        AutomationProperties.SetName(StatsButton, (string)StatsButton.ToolTip);
        _statistics?.Update(_snapshot, _quota, Polish);
    }
}

internal sealed class StatisticsView(Pool initial) : StackPanel
{
    internal Action? Back;
    internal static Brush Paint(string hex) { var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); brush.Freeze(); return brush; }
    internal static readonly Brush Ink = Paint("#101118");
    private static readonly Brush Accent = Paint("#ABC6FF");
    private static readonly Brush Muted = Paint("#B0B3C6");
    private static readonly Brush Surface = Paint("#242635");
    private static readonly Brush[] ColorsByRank = [Paint("#749DFF"), Paint("#8F93FF"), Paint("#AA8AFF"), Paint("#BD8DDE"), Paint("#CA9CCF")];
    private ScrollViewer? list;
    private StackPanel chart = null!, drawer = null!;
    private Pool pool = initial;
    private bool pl, map, shortWindow, expanded;
    private DateTimeOffset? reset;
    private DateTime? day;
    private string? selected;
    private SessionMonitorSnapshot? snapshot;
    private QuotaSnapshot? quota;
    private PeriodUsage data = null!;
    private Dictionary<(Pool, bool), Period[]> periods = [];
    private IReadOnlyList<SessionDelegationMatcher.Delegation> links = [];
    private string L(string polish, string english) => pl ? polish : english;
    private static string PoolName(Pool p) => p switch { Pool.Codex => "Codex", Pool.Gemini => "Gemini", _ => "Claude / GPT" };
    private static string Stamp(DateTimeOffset t) => t.ToLocalTime().ToString("dd.MM HH:mm");
    private static string Value(double n) => n > 0 && n < 0.01 ? "<0.01" : n.ToString("0.##");
    private static string Cost(double n) => "≈" + Value(n) + "%";
    private static string Duration(Interval[] work)
    {
        var seconds = work.Sum(w => (w.End - w.Start).TotalSeconds);
        return seconds <= 0 ? "—" : seconds < 60 ? $"{Math.Ceiling(seconds)} s" : seconds < 3600 ? $"{(int)seconds / 60} min" : $"{(int)seconds / 3600} h {(int)seconds / 60 % 60:00} min";
    }

    internal void Update(SessionMonitorSnapshot next, QuotaSnapshot? current, bool polish)
    {
        if (snapshot != null && pl == polish && quota == current && ReferenceEquals(snapshot.Capacities, next.Capacities)
            && next.TimestampUtc - snapshot.TimestampUtc < TimeSpan.FromMinutes(1)
            && snapshot.Sessions.Select(s => s.Log).SequenceEqual(next.Sessions.Select(s => s.Log))) return;
        pl = polish;
        quota = current;
        data = new(next, current);
        foreach (var p in Enum.GetValues<Pool>())
            foreach (var small in new[] { false, true }) periods[(p, small)] = data.Periods(p, small);
        if (snapshot == null && periods[(pool, false)].Length == 0)
            pool = Enum.GetValues<Pool>().FirstOrDefault(p => periods[(p, false)].Length > 0, pool);
        snapshot = next;
        links = SessionDelegationMatcher.Combine(next.Sessions.Select(s => s.Log).ToArray(), SessionDelegationMatcher.ReadLinks());
        Width = 1440; Height = 810; Background = Ink;
        Typography.SetNumeralAlignment(this, FontNumeralAlignment.Tabular);
        double offset = list?.VerticalOffset ?? 0;
        Draw();
        list?.ScrollToVerticalOffset(offset);
    }

    private TextBlock Label(string text, double size = 17, Brush? color = null) => new()
    {
        Text = text,
        Foreground = color ?? Brushes.White,
        FontSize = size,
        TextWrapping = TextWrapping.Wrap,
        Margin = new(0, 3, 0, 3)
    };
    private readonly ResourceDictionary styles = new() { Source = new Uri("/AntigravityQuotaTray;component/UI/StatisticsChrome.xaml", UriKind.Relative) };
    private Button Button(Panel parent, string title, Action action, bool active = false)
    {
        var button = new Button
        {
            Style = (Style)styles["StatisticsControl"],
            Content = title,
            ToolTip = title,
            Background = active ? Surface : Brushes.Transparent,
            Foreground = active ? Accent : Muted,
            BorderBrush = Brushes.Transparent,
            Padding = new(16, 10, 16, 10),
            Margin = new(2),
            FontSize = 17
        };
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) => { action(); Draw(); };
        parent.Children.Add(button);
        return button;
    }
    private Button Icon(Panel parent, string title, string path, Action action, bool active = false)
    {
        var b = Button(parent, title, action, active);
        b.Content = new System.Windows.Shapes.Path { Data = Geometry.Parse(path), Fill = b.Foreground, Width = 20, Height = 20, Stretch = Stretch.Uniform };
        return b;
    }
    private DockPanel Band(int height)
    {
        var panel = new DockPanel { Margin = new(68, 0, 68, 0), Height = height, LastChildFill = false };
        Children.Add(panel); return panel;
    }
    private static StackPanel Side(DockPanel panel, Dock side)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(line, side); panel.Children.Add(line); return line;
    }

    private void Change(Pool p, bool small, DateTimeOffset? end = null)
    { pool = p; shortWindow = small; reset = end; day = null; selected = null; expanded = false; }

    private void Draw()
    {
        Children.Clear();
        var header = Band(96);
        var line = Side(header, Dock.Left);
        Icon(line, L("Wstecz", "Back"), "M10 0 L0 10 10 20 12 18 5 11 20 11 20 9 5 9 12 2Z", () => Back?.Invoke());
        Button(line, "Codex", () => Change(Pool.Codex, false), pool == Pool.Codex);
        var ag = Label("   Antigravity  /", 16, Muted); ag.VerticalAlignment = VerticalAlignment.Center; line.Children.Add(ag);
        foreach (var p in new[] { Pool.Gemini, Pool.Claude })
            Button(line, PoolName(p), () => Change(p, false), pool == p);
        line = Side(header, Dock.Right);
        Button(line, L("Tydzień", "Week"), () => Change(pool, false), !shortWindow && day == null);
        if (periods[(pool, true)].Length > 0 || (pool switch { Pool.Codex => quota?.Codex5h, Pool.Gemini => quota?.Gemini5h, _ => quota?.Claude5h }) != null)
            Button(line, "5 h", () => Change(pool, true), shortWindow);
        var options = periods[(pool, shortWindow)];
        if (options.Length == 0) { Band(100).Children.Add(Label(L("Brak odczytu z datą resetu.", "No reading with a reset date."))); return; }
        int index = Math.Max(0, Array.FindIndex(options, p => p.End == reset));
        var period = options[index];
        var start = period.Start;
        var end = period.End;
        Button(line, "‹", () => Change(pool, shortWindow, options[index + 1].End)).IsEnabled = index + 1 < options.Length;
        var range = Label(shortWindow ? $"{Stamp(start)} – {Stamp(end)}" : $"{start.LocalDateTime:dd.MM} – {end.LocalDateTime:dd.MM.yyyy}", 17);
        range.VerticalAlignment = VerticalAlignment.Center; range.ToolTip = Stamp(start) + " – " + Stamp(end); line.Children.Add(range);
        Button(line, "›", () => Change(pool, shortWindow, index == 1 ? null : options[index - 1].End)).IsEnabled = index > 0;
        Icon(line, "Ranking", "M0 0h20v4H0z M0 8h14v4H0z M0 16h8v4H0z", () => map = false, !map);
        Icon(line, L("Mapa", "Map"), "M0 0h10v20H0z M12 0h8v11h-8z M12 13h8v7h-8z", () => map = true, map);
        var summary = Band(145);
        var now = snapshot!.TimestampUtc;
        if (!shortWindow)
        {
            var totals = data.Charges.Where(c => c.Pool == pool && c.Time >= start && c.Time < end)
                .GroupBy(c => c.Time.LocalDateTime.Date).ToDictionary(g => g.Key, g => g.Sum(c => c.Weekly));
            line = Side(summary, Dock.Right);
            if (day < start.LocalDateTime.Date || day > end.AddTicks(-1).LocalDateTime.Date) day = null;
            for (var d = start.LocalDateTime.Date; d <= end.AddTicks(-1).LocalDateTime.Date; d = d.AddDays(1))
            {
                var date = d;
                var b = Button(line, $"{d:dd.MM}\n{(totals.TryGetValue(d, out var n) ? Value(n) + "%" : "—")}", () => { day = day == date ? null : date; selected = null; }, day == date);
                b.Padding = new(9, 5, 9, 5);
                b.IsEnabled = d <= now.LocalDateTime.Date;
                var column = new StackPanel { Width = 54 };
                var shape = new Grid { Height = 56 };
                shape.Children.Add(new Border
                {
                    Width = 32,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    CornerRadius = new(4),
                    Height = Math.Max(2, 56 * n / Math.Max(0.001, totals.Values.DefaultIfEmpty().Max())),
                    Background = day == date ? Accent : ColorsByRank[1]
                });
                column.Children.Add(shape);
                var caption = Label(d.ToString("dd.MM"), 14, day == date ? Accent : Muted); caption.HorizontalAlignment = HorizontalAlignment.Center;
                column.Children.Add(caption); b.Content = column; b.ToolTip = d.ToString("dd.MM") + " · " + (totals.ContainsKey(date) ? Cost(n) : "—");
            }
            if (day is { } chosen)
            {
                if (new DateTimeOffset(chosen) > start) start = new(chosen);
                if (new DateTimeOffset(chosen.AddDays(1)) < end) end = new(chosen.AddDays(1));
            }
        }
        var rows = data.Rows(pool, shortWindow, start, end);
        var total = rows.Sum(r => r.Cost);
        var samples = period.Samples.Where(r => r.Time >= start && r.Time < end).ToArray();
        var last = samples.LastOrDefault();
        var prior = period.Samples.LastOrDefault(r => r.Time < start);
        double? baseline = start == period.Start ? 100 : prior != null && start - prior.Time <= TimeSpan.FromMinutes(30) ? prior.Left : null;
        var used = baseline - last?.Left;
        var limit = TimeSpan.FromMinutes(30);
        bool partial = baseline == null || last == null || samples[0].Time - start > limit || (now < end ? now : end) - last.Time > limit ||
            samples.Zip(samples.Skip(1)).Any(x => x.Second.Time - x.First.Time > limit || x.Second.Left > x.First.Left + 1);
        line = Side(summary, Dock.Left);
        void Metric(string caption, string value, string hint, Brush color, int size)
        {
            var item = new StackPanel { Margin = new(0, 0, 38, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = hint };
            item.Children.Add(Label(caption, 15, Muted));
            var number = Label(value, size, color); number.FontWeight = FontWeights.SemiBold;
            item.Children.Add(number); line.Children.Add(item);
        }
        var note = partial ? L("Niepełna historia odczytów", "Partial reading history") : "";
        Metric(L("Zużycie", "Usage") + (partial ? "  ◌" : ""), used >= 0 ? Value(used.Value) + "%" : "—",
            (last == null ? "" : Stamp(last.Time) + "  ") + note, Brushes.White, 44);
        Metric(L("Czaty", "Chats"), rows.Length == 0 ? "—" : Cost(total),
            L("Szacunek z lokalnych logów", "Estimate from local logs"), Accent, 28);
        if (used >= 0 && rows.Length > 0)
            Metric("Δ", $"{used - total:+0.##;-0.##;0}%", L("Odczyt minus szacunek", "Reading minus estimate"),
                Math.Abs(used.Value - total) > 5 ? Brushes.Wheat : Muted, 21);
        if (rows.Length == 0) { Band(80).Children.Add(Label(L("Brak danych", "No data"), 22, Muted)); return; }
        Metric($"Top {Math.Min(3, rows.Length)}", $"{rows.Take(3).Sum(r => r.Cost) / total:P0}",
            L("Udział w kosztach czatów", "Share of attributed cost"), Muted, 21);
        var body = Band(530); body.LastChildFill = true;
        var detail = rows.FirstOrDefault(r => r.Chat.Id == selected);
        if (detail != null)
        {
            drawer = new StackPanel { Margin = new(22) };
            var tray = new Border
            {
                Width = 390,
                Background = Paint("#1B1D29"),
                CornerRadius = new(14),
                Margin = new(30, 0, 0, 0),
                Child = new ScrollViewer { Content = drawer, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
            };
            DockPanel.SetDock(tray, Dock.Right); body.Children.Add(tray);
            Details(detail, start, end);
        }
        chart = new StackPanel();
        var scroll = list = new ScrollViewer { Content = chart, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        body.Children.Add(scroll);
        var tiles = rows.Take(5).Select((r, i) => new Tile(r.Chat.Title, r.Cost, r, i)).ToList();
        if (rows.Length > 5) tiles.Add(new(L("Pozostałe", "Other") + $" ({rows.Length - 5})", rows.Skip(5).Sum(r => r.Cost), null));
        if (map)
        {
            var grid = new Grid { Height = 465, ClipToBounds = true };
            chart.Children.Add(grid);
            Split(grid, tiles, detail == null ? 1304 : 884, 465);
        }
        else foreach (var t in tiles.Where(t => t.Row != null)) Rank(t, rows[0].Cost);
        if (rows.Length > 5)
        {
            Button(chart, $"{tiles[^1].Title}   {Cost(tiles[^1].Cost)}   {(expanded ? "−" : "+")}", () => expanded = !expanded);
            if (expanded) foreach (var r in rows.Skip(5)) Rank(new(r.Chat.Title, r.Cost, r), rows[0].Cost);
        }
    }

    private record Tile(string Title, double Cost, UsageRow? Row, int Index = 5);
    private Button TileButton(Panel panel, Tile t)
    {
        var b = Button(panel, t.Title + " · " + Cost(t.Cost), () =>
        {
            if (t.Row == null) expanded = !expanded;
            else selected = selected == t.Row.Chat.Id ? null : t.Row.Chat.Id;
        }, t.Row != null && selected == t.Row.Chat.Id);
        b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        return b;
    }

    private void Rank(Tile t, double max)
    {
        var b = TileButton(chart, t);
        b.Height = 87; b.Padding = new(12, 6, 16, 6);
        var row = new DockPanel();
        var color = t.Index < 5 ? ColorsByRank[t.Index] : Muted;
        var index = Label(t.Index < 5 ? $"0{t.Index + 1}" : "·", 24, color); index.Width = 60; index.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(index);
        var metrics = new StackPanel { Width = 150, HorizontalAlignment = HorizontalAlignment.Right };
        var cost = Label(Cost(t.Cost), 23); cost.TextAlignment = TextAlignment.Right;
        var time = Label(Duration(t.Row!.Work), 15, Muted); time.TextAlignment = TextAlignment.Right;
        metrics.Children.Add(cost); metrics.Children.Add(time); DockPanel.SetDock(metrics, Dock.Right); row.Children.Add(metrics);
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = Label(t.Title, 21);
        title.TextWrapping = TextWrapping.NoWrap; title.TextTrimming = TextTrimming.CharacterEllipsis;
        stack.Children.Add(title);
        var rail = new Grid { Height = 10, Margin = new(0, 9, 0, 0) };
        rail.Children.Add(new Border { Background = Surface, CornerRadius = new(5) });
        rail.Children.Add(new Border { Background = color, CornerRadius = new(5), RenderTransform = new ScaleTransform(t.Cost / max, 1) });
        stack.Children.Add(rail); row.Children.Add(stack);
        b.Content = row;
    }

    private void Split(Grid grid, List<Tile> tiles, double width, double height)
    {
        if (tiles.Count == 1)
        {
            var t = tiles[0];
            var b = TileButton(grid, t);
            b.Margin = new(3); b.Padding = new(Math.Min(20, width / 10), 4, Math.Min(20, width / 10), 4); b.ClipToBounds = true;
            b.Background = t.Index < 5 ? ColorsByRank[t.Index] : Surface;
            var color = t.Index < 5 ? Ink : Muted;
            var stack = new StackPanel();
            if (width > 85 && height > 40)
            {
                var amount = Label(Cost(t.Cost), width > 190 && height > 115 ? 30 : 16, color); amount.FontWeight = FontWeights.SemiBold;
                stack.Children.Add(amount);
                if (height > 82 && width > 115)
                {
                    var title = Label(t.Title, width > 190 ? 20 : 15, color); title.TextTrimming = TextTrimming.CharacterEllipsis;
                    title.MaxHeight = Math.Min(64, height - 60); stack.Children.Add(title);
                }
            }
            b.Content = stack; return;
        }
        double total = tiles.Sum(t => t.Cost);
        int cut = Enumerable.Range(1, tiles.Count - 1).MinBy(i => Math.Abs(tiles.Take(i).Sum(t => t.Cost) - total / 2));
        int slot = 0;
        foreach (var part in new[] { tiles.Take(cut).ToList(), tiles.Skip(cut).ToList() })
        {
            var share = part.Sum(t => t.Cost) / total;
            var size = new GridLength(share, GridUnitType.Star);
            var child = new Grid { ClipToBounds = true };
            if (width >= height) { grid.ColumnDefinitions.Add(new() { Width = size }); Grid.SetColumn(child, slot); }
            else { grid.RowDefinitions.Add(new() { Height = size }); Grid.SetRow(child, slot); }
            grid.Children.Add(child);
            Split(child, part, width >= height ? width * share : width, width >= height ? height : height * share);
            slot++;
        }
    }
    private void Details(UsageRow row, DateTimeOffset start, DateTimeOffset end)
    {
        var log = row.Chat.Log;
        var related = links.Where(l => (l.Source == log || l.Target == log) && l.Time >= start && l.Time < end).OrderBy(l => l.Time).ToArray();
        var tracks = new List<(Pool Pool, UsageRow Row, bool Short)> { (pool, row, shortWindow) };
        foreach (var other in related.Select(l => l.Source == log ? l.Target : l.Source).Distinct())
        {
            foreach (var p in Enum.GetValues<Pool>().Where(p => (p == Pool.Codex) == (other.Provider == AiProvider.Codex)))
            {
                bool small = shortWindow && periods[(p, true)].Any(x => x.Start < end && x.End > start);
                var target = data.Rows(p, small, start, end).FirstOrDefault(r => r.Chat.Log == other);
                if (target != null) tracks.Add((p, target, small));
            }
        }
        var times = tracks.SelectMany(t => t.Row.Events.Concat(t.Row.Work.SelectMany(w => new[] { w.Start, w.End }))).Concat(related.Select(l => l.Time)).ToArray();
        var a = times.Min();
        var b = times.Max();
        var close = Button(drawer, "×", () => selected = null); close.HorizontalAlignment = HorizontalAlignment.Right; close.FontSize = 24;
        drawer.Children.Add(Label(row.Chat.Title, 22, Accent));
        drawer.Children.Add(Label(Stamp(a) + " — " + Stamp(b), 15, Muted));
        foreach (var (p, r, small) in tracks)
        {
            drawer.Children.Add(Label(PoolName(p) + "   " + Cost(r.Cost) + (small ? " / 5 h" : " / " + L("tydz.", "wk")) + "   ·   " + Duration(r.Work)));
            var track = new Canvas { Margin = new(0, 8, 0, 14), Height = 18, Background = Surface, ClipToBounds = true };
            drawer.Children.Add(track);
            track.SizeChanged += (_, _) =>
            {
                track.Children.Clear();
                double X(DateTimeOffset t) => Math.Max(0, track.ActualWidth - 2) * (t - a).Ticks / Math.Max(1, (b - a).Ticks);
                void Mark(DateTimeOffset from, DateTimeOffset to, Brush brush, int height)
                {
                    var bar = new Border { Background = brush, Width = Math.Max(2, X(to) - X(from)), Height = height, ToolTip = Stamp(from) + " – " + Stamp(to) };
                    Canvas.SetLeft(bar, X(from)); Canvas.SetTop(bar, (18 - height) / 2); track.Children.Add(bar);
                }
                foreach (var w in r.Work) Mark(w.Start, w.End, Accent, 8);
                foreach (var t in r.Events.DistinctBy(t => (int)X(t))) Mark(t, t, Accent, 8);
                foreach (var l in related.Where(l => l.Source == r.Chat.Log || l.Target == r.Chat.Log)) Mark(l.Time, l.Time, Brushes.Gold, 18);
            };
            if (r != row) drawer.Children.Add(Label(r.Chat.Title, 15, Muted));
        }
        foreach (var link in related)
        {
            var other = link.Source == log ? link.Target : link.Source;
            var charge = data.Charges.Where(c => c.Chat.Log == other && c.Weekly > 0).MinBy(c => (c.Time - link.Time).Duration());
            var window = charge == null ? null : periods[(charge.Pool, false)].FirstOrDefault(w => charge.Time >= w.Start && charge.Time < w.End);
            var text = Stamp(link.Time) + (link.Probable ? L(" · prawdopodobne", " · probable") : "") + (link.Source == log ? " → " : " ← ") + other.Title;
            var button = Button(drawer, text, () => { Change(charge!.Pool, false, window!.End); selected = other.Id; });
            button.Content = Label(text, 15, Brushes.Wheat); button.ToolTip = L("Delegacja · koszt całego czatu w zakresie", "Delegation · whole chat cost in range");
            button.IsEnabled = window != null;
        }
    }
}
