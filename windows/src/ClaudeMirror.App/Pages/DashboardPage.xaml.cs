using System.Globalization;
using ClaudeMirror.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ClaudeMirror.App.Pages;

public sealed partial class DashboardPage : Page
{
    private const double Cell = 14;
    private const double Gap = 3;
    private static readonly string[] Weekdays = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];

    public MainViewModel Vm => App.Vm;

    public DashboardPage()
    {
        InitializeComponent();
        Vm.PropertyChanged += OnVmPropertyChanged;
        Unloaded += (_, _) => Vm.PropertyChanged -= OnVmPropertyChanged;
        ApplyBars();
        BuildRhythm();
        BuildRhythmLegend();
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.FiveHourBudgetText) or nameof(MainViewModel.SevenDayBudgetText))
            ApplyBars();
        else if (e.PropertyName == nameof(MainViewModel.RhythmGrid))
            BuildRhythm();
    }

    private void ApplyBars()
    {
        var p = Vm.LastPressure;
        FiveHourBar.Value = (p?.FiveHourFraction ?? 0) * 100;
        SevenDayBar.Value = (p?.WeeklyFraction ?? 0) * 100;

        var brush = Vm.PressureBrush as SolidColorBrush;
        var color = brush?.Color ?? Microsoft.UI.Colors.Gray;
        FiveHourBar.Foreground = new SolidColorBrush(color);
        SevenDayBar.Foreground = new SolidColorBrush(color);
    }

    /// <summary>
    /// GitHub-style activity grid: weekdays as rows, hours as columns, one rounded square per hour.
    /// Shade levels are quartiles of the non-empty cells, like GitHub's contribution graph.
    /// </summary>
    private void BuildRhythm()
    {
        var grid = Vm.RhythmGrid;
        RhythmCells.Children.Clear();
        RhythmCells.RowDefinitions.Clear();
        RhythmCells.ColumnDefinitions.Clear();
        if (grid.Length != 7) return;

        RhythmCells.ColumnSpacing = Gap;
        RhythmCells.RowSpacing = Gap;
        RhythmCells.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int h = 0; h < 24; h++) RhythmCells.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Cell) });
        RhythmCells.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int d = 0; d < 7; d++) RhythmCells.RowDefinitions.Add(new RowDefinition { Height = new GridLength(Cell) });

        var labelBrush = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

        // Hour labels every 3 hours along the top (GitHub puts months there).
        for (int h = 0; h < 24; h += 3)
        {
            var label = Label($"{h:00}", labelBrush);
            Grid.SetRow(label, 0);
            Grid.SetColumn(label, h + 1);
            Grid.SetColumnSpan(label, 3);
            RhythmCells.Children.Add(label);
        }

        var thresholds = Quartiles(grid.SelectMany(r => r).Where(v => v > 0).ToList());
        var levels = MainViewModel.Colors.Heat.Select(c => new SolidColorBrush(Windows.UI.Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue))).ToArray();

        for (int d = 0; d < 7; d++)
        {
            var day = Label(Weekdays[d], labelBrush);
            day.Margin = new Thickness(0, 0, 4, 0);
            day.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(day, d + 1);
            RhythmCells.Children.Add(day);

            for (int h = 0; h < 24; h++)
            {
                var turns = grid[d][h];
                var cell = new Border
                {
                    Width = Cell,
                    Height = Cell,
                    CornerRadius = new CornerRadius(3),
                    Background = levels[Level(turns, thresholds)],
                };
                ToolTipService.SetToolTip(cell, $"{turns:N0} turn{(turns == 1 ? "" : "s")} · {Weekdays[d]} {h:00}:00–{(h + 1) % 24:00}:00");
                Grid.SetRow(cell, d + 1);
                Grid.SetColumn(cell, h + 1);
                RhythmCells.Children.Add(cell);
            }
        }
    }

    private void BuildRhythmLegend()
    {
        var labelBrush = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        RhythmLegend.Children.Add(Label("Less", labelBrush, 11));
        foreach (var c in MainViewModel.Colors.Heat)
            RhythmLegend.Children.Add(new Border
            {
                Width = 11,
                Height = 11,
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue)),
            });
        RhythmLegend.Children.Add(Label("More", labelBrush, 11));
    }

    /// <summary>0 for no turns, otherwise 1-4 by which quartile of the non-empty cells the value falls in.</summary>
    private static int Level(int turns, double[] q) =>
        turns <= 0 ? 0 : turns <= q[0] ? 1 : turns <= q[1] ? 2 : turns <= q[2] ? 3 : 4;

    private static double[] Quartiles(List<int> values)
    {
        if (values.Count == 0) return [0, 0, 0];
        values.Sort();
        double At(double f) => values[(int)Math.Floor(f * (values.Count - 1))];
        return [At(0.25), At(0.5), At(0.75)];
    }

    private static TextBlock Label(string text, Brush brush, double size = 10) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = brush,
        VerticalAlignment = VerticalAlignment.Center,
        TextLineBounds = TextLineBounds.Tight,
    };
}
