using static AIQuota.Localization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AIQuota;

sealed class Overlay : Window
{
    readonly StackPanel strip = new() { Width = 184, Spacing = 16 };
    readonly List<(TextBlock Text, long End)> clocks = [];
    public event Action? WarmupRequested;
    public event Action<UsagePeriod>? UsageRequested;

    public Overlay()
    {
        Title = "AIQuota";
        FontFamily = new FontFamily("Segoe UI");
        WindowDecorations = WindowDecorations.None;
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        Content = new ScrollViewer { Content = new Border { Child = strip, Padding = new Thickness(14, 10) } };
        PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
        };
    }

    static TextBlock Label(string value, double size, double opacity = 1) =>
        new() { Text = value, FontSize = size, Opacity = opacity, VerticalAlignment = VerticalAlignment.Center };

    static long? VisibleReset(Pool pool) =>
        pool.FrozenSeconds == null && pool.Reset is > 0 and <= 253402300799 ? pool.Reset : null;

    internal static long? CodexReset(Pool[] pools)
    {
        var windows = pools.Where(p => p.Id.StartsWith("codex/", StringComparison.Ordinal)
            && p.WindowMinutes is 300 or 10080);
        var exhaustedWeek = windows.FirstOrDefault(p => p.WindowMinutes == 10080 && p.Remaining <= 0);
        return exhaustedWeek != null ? VisibleReset(exhaustedWeek) : windows.Min(VisibleReset);
    }

    public void RenderData(IEnumerable<Reading> readings, Settings settings)
    {
        strip.Children.Clear();
        clocks.Clear();
        foreach (var reading in readings)
        {
            var panel = new StackPanel { Spacing = 6 };
            var title = Label(reading.Provider.Name, 12);
            if (reading.Due > 0)
                ToolTip.SetTip(title, $"{T("Next check")} · {DateTimeOffset.FromUnixTimeSeconds(reading.Due).ToLocalTime():HH:mm:ss}");
            title.FontWeight = FontWeight.SemiBold;
            title.TextWrapping = TextWrapping.Wrap;
            var header = new DockPanel();
            if (reading.Provider is IWarmupProvider)
            {
                var button = new Button
                {
                    Content = T("Warm Up"), FontSize = 11, Padding = new Thickness(7, 2),
                    MinHeight = 22
                };
                var tip = T("Automatic warm-up is off. Open warm-up settings.");
                if (reading.NeedsWarmup(settings))
                {
                    button.Background = new SolidColorBrush(Color.Parse("#FFAD32"));
                    button.Foreground = new SolidColorBrush(Color.Parse("#321B00"));
                    tip = settings.CodexWarmup ? T("Warm-up pending. Automatic warm-up is on.") :
                        T("Warm-up recommended. Open settings to review and send.");
                }
                else if (settings.CodexWarmup)
                {
                    button.Background = new SolidColorBrush(Color.Parse("#087865"));
                    button.Foreground = Brushes.White;
                    tip = T("Automatic warm-up is on. Open warm-up settings.");
                }
                ToolTip.SetTip(button, tip);
                button.Click += (_, _) => WarmupRequested?.Invoke();
                DockPanel.SetDock(button, Dock.Right);
                header.Children.Add(button);
            }
            if (reading.Provider is CodexProvider)
            {
                header.Children.Add(title);
                var indicator = Label(reading.Refreshing ? T("Refresh") : "", 12);
                indicator.Margin = new Thickness(8, 0, 0, 0);
                header.Children.Add(indicator);
                if (!reading.Refreshing && !reading.IsStale && CodexReset(reading.DisplayPools) is long endTime)
                    clocks.Add((indicator, endTime));
            }
            else
            {
                if (reading.Refreshing)
                {
                    var indicator = Label(T("Refreshing…"), 11, .8);
                    indicator.Margin = new Thickness(0, 0, 6, 0);
                    DockPanel.SetDock(indicator, Dock.Right);
                    header.Children.Add(indicator);
                }
                header.Children.Add(title);
            }
            panel.Children.Add(header);
            if (reading.Status.Length > 0)
            {
                var status = Label(TranslateStatus(reading.Status).TrimStart(' ', '·'), 11, .85);
                status.TextWrapping = TextWrapping.Wrap;
                panel.Children.Add(status);
            }
            var pools = new StackPanel { Spacing = 10 };
            panel.Children.Add(pools);
            strip.Children.Add(panel);
            foreach (var pool in reading.DisplayPools)
            {
                var column = new StackPanel { Spacing = 3 };
                var name = Label(PoolName(pool), 11, .78);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                ToolTip.SetTip(name, PoolName(pool));
                var caption = new DockPanel();
                var date = Label("—", 11, .85);
                var clock = Label("—", 11, .78);
                if (!reading.IsStale && VisibleReset(pool) is long reset)
                {
                    var local = DateTimeOffset.FromUnixTimeSeconds(reset).ToLocalTime();
                    date.Text = $"{local:MM-dd HH:mm}";
                    ToolTip.SetTip(date, $"{T("Reset")} · {local:yyyy-MM-dd HH:mm:ss zzz}");
                    clocks.Add((clock, reset));
                }
                date.Margin = new Thickness(5, 0, 0, 0);
                DockPanel.SetDock(date, Dock.Right);
                caption.Children.Add(date);
                caption.Children.Add(name);
                column.Children.Add(caption);
                var line = new DockPanel();
                var percent = Label(pool.Percent, 17);
                if (reading.DisplayPools != reading.Pools && !reading.Pools.Contains(pool))
                    ToolTip.SetTip(percent, T("Local Codex snapshot · pending CLI confirmation"));
                percent.FontWeight = FontWeight.SemiBold;
                line.Children.Add(percent);
                clock.HorizontalAlignment = HorizontalAlignment.Right;
                line.Children.Add(clock);
                column.Children.Add(line);
                var brush = new SolidColorBrush(Color.Parse(pool.Remaining <= 10 ? "#E48149" :
                    reading.Provider is CodexProvider ? "#17B39B" : "#658DE8"));
                column.Children.Add(new Border
                {
                    Height = 4, CornerRadius = new(2), Background = new SolidColorBrush(Color.Parse("#308899AA")),
                    Child = new Border { Background = brush, CornerRadius = new(2),
                        RenderTransformOrigin = RelativePoint.TopLeft,
                        RenderTransform = new ScaleTransform((double)pool.Remaining / 100, 1) }
                });
                if (reading.TokenWindows.TryGetValue(pool.Id, out var usage) &&
                    (usage.Current != null || usage.Previous != null))
                {
                    var row = new DockPanel();
                    row.Children.Add(Label(T("Local tokens"), 11, .78));
                    var value = Label(Compact(usage.Current), 11);
                    value.HorizontalAlignment = HorizontalAlignment.Right;
                    value.FontWeight = FontWeight.SemiBold;
                    row.Children.Add(value);
                    var detail = T("Local sessions · all accounts");
                    if (usage.Current is long count && pool.Reset is long end && pool.WindowMinutes is int minutes)
                    {
                        var start = DateTimeOffset.FromUnixTimeSeconds(end - minutes * 60L).ToLocalTime();
                        detail += $"\n{T("Since")} {start:MM-dd HH:mm} · {count:N0}";
                    }
                    if (usage.Previous is long last && usage.PreviousEnd is long prior)
                        detail += $"\n{T("Last reset")} {DateTimeOffset.FromUnixTimeSeconds(prior).ToLocalTime():MM-dd HH:mm} · {last:N0}";
                    var open = new Button
                    {
                        Content = row, Padding = new Thickness(0), MinHeight = 0,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                        Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)
                    };
                    open.Click += (_, _) => UsageRequested?.Invoke(pool.WindowMinutes == 10080
                        ? UsagePeriod.Week : UsagePeriod.FiveHours);
                    ToolTip.SetTip(open, detail + "\n" + T("Usage history…"));
                    column.Children.Add(open);
                }
                pools.Children.Add(column);
            }
        }
        Tick();
    }

    public void Tick()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var (text, end) in clocks)
            text.Text = FormatTime(end - now);
    }

    internal static string Compact(long? count) => count switch
    {
        null => "—",
        >= 1_000_000_000 => $"{count / 1e9:0.##}B",
        >= 1_000_000 => $"{count / 1e6:0.##}M",
        >= 1_000 => $"{count / 1e3:0.##}K",
        _ => count.Value.ToString()
    };

    static string FormatTime(long left) => left <= 0 ? T("Pending") : left >= 86400
        ? $"{left / 86400}{T("d")} {left / 3600 % 24:00}:{left / 60 % 60:00}"
        : $"{left / 3600:00}:{left / 60 % 60:00}:{left % 60:00}";
}
