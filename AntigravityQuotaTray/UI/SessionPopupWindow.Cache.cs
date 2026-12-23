using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using static AntigravityQuotaTray.UI.SessionChartDrawing;

namespace AntigravityQuotaTray.UI;

public partial class SessionPopupWindow
{
    private sealed record GuideRow(AiProvider Provider, string Model, CacheProfile Profile);
    private GuideRow[] _guideRows = [];
    private bool? _guidePolish;

    private void RenderCacheGuide(IEnumerable<ConversationSession> sessions)
    {
        var rows = sessions.Where(s => (_provider is null || s.Provider == _provider) &&
                !string.IsNullOrWhiteSpace(s.Log.CurrentModel) && _snapshot.TimestampUtc - s.LastActivityUtc <= TimeSpan.FromDays(21))
            .DistinctBy(s => CacheCalibrator.Key(s.Provider, s.Log.CurrentModel))
            .Select(s => new GuideRow(s.Provider, s.Log.CurrentModel!, s.CacheProfile))
            .OrderBy(row => row.Provider).ThenByDescending(row => row.Profile.Samples).ThenBy(row => row.Model).ToArray();
        if (_guidePolish == Polish && rows.SequenceEqual(_guideRows)) return;
        _guidePolish = Polish;
        _guideRows = rows;
        CacheGuide.Children.Clear();

        TextBlock Label(string text, System.Windows.Media.Brush color, double size = 11) =>
            new() { Text = text, Foreground = color, FontSize = size, TextWrapping = TextWrapping.Wrap };

        var title = Label(Polish ? "Szacowana szansa na odczyt z cache" : "Estimated chance of cache reuse", Text, 12);
        title.FontWeight = FontWeights.SemiBold;
        CacheGuide.Children.Add(title);
        var legend = new WrapPanel { Margin = new Thickness(0, 4, 0, 4) };
        CacheGuide.Children.Add(legend);
        void Phase(CacheWarmthState state, string description)
        {
            var label = Label(description, WarmthColor(state));
            label.Margin = new Thickness(0, 0, 12, 2);
            legend.Children.Add(label);
        }
        Phase(CacheWarmthState.Hot, Polish ? "Gorący ≥95%" : "Hot ≥95%");
        Phase(CacheWarmthState.Warm, Polish ? "Ciepły 50–95%" : "Warm 50–95%");
        Phase(CacheWarmthState.Cooling, Polish ? "❆ Stygnący 10–50%" : "❆ Cooling 10–50%");
        Phase(CacheWarmthState.Cold, Polish ? "❄ Zamrożony <10%" : "❄ Frozen <10%");
        CacheGuide.Children.Add(Label(Polish
            ? "Timer odlicza do następnego progu. Tabela pokazuje czas od ostatniego wywołania w sesji (min:s). ~ oznacza za mało danych dla progu."
            : "The timer counts down to the next threshold. Times below start at the last model call (min:s). ~ marks limited data for a threshold.", Muted));
        if (rows.Length == 0)
            CacheGuide.Children.Add(Label(Polish ? "Trwa kalibracja" : "Calibrating", Text));

        foreach (var group in rows.GroupBy(row => row.Provider))
        {
            var grid = new Grid { Margin = new Thickness(0, 6, 0, 2) };
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            for (var i = 0; i < 4; i++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            CacheGuide.Children.Add(grid);
            void Cell(int column, string value, System.Windows.Media.Brush color)
            {
                var cell = Label(value, color, 10.5);
                Typography.SetNumeralAlignment(cell, FontNumeralAlignment.Tabular);
                cell.Margin = new Thickness(column == 0 ? 0 : 7, 1, 0, 1);
                cell.HorizontalAlignment = column == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                Grid.SetColumn(cell, column);
                Grid.SetRow(cell, grid.RowDefinitions.Count - 1);
                grid.Children.Add(cell);
            }
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Cell(0, SessionPopupText.Provider(group.Key), Text);
            Cell(1, "95%", Hot);
            Cell(2, "50%", Cache);
            Cell(3, "10%", Brushes.White);
            Cell(4, Polish ? "Próby" : "Samples", Muted);
            foreach (var row in group)
            {
                var p = row.Profile;
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Cell(0, row.Model, Text);
                Cell(1, Time(p.HotEnd, p.HotMeasured), Hot);
                Cell(2, Time(p.WarmEnd, p.WarmMeasured), Cache);
                Cell(3, Time(p.CoolingEnd, p.CoolingMeasured), Brushes.White);
                Cell(4, p.Samples.ToString(), Muted);
            }
        }
        CacheGuide.Children.Add(Label(Polish
            ? "Szacunek z ostatnich 21 dni. Sukces oznacza odczyt ≥80% poprzedniego kontekstu. Rzeczywisty odczyt poznamy po kolejnym zapytaniu."
            : "Estimated over 21 days. Success means reading ≥80% of the previous context. Actual reuse is known after the next request.", Muted, 10.5));

        static string Time(TimeSpan end, bool measured) => (measured ? "" : "~") + LiveHudStateController.FormatTtl(end);
    }
}
