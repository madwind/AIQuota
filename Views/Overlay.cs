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

    public void RenderData(IEnumerable<Reading> readings, Settings settings)
    {
        strip.Children.Clear();
        clocks.Clear();
        foreach (var reading in readings)
        {
            var panel = new StackPanel { Spacing = 6 };
            var title = Label(reading.Provider.Name, 12);
            if (reading.Due > 0)
                ToolTip.SetTip(title, $"Next check · {DateTimeOffset.FromUnixTimeSeconds(reading.Due).ToLocalTime():HH:mm:ss}");
            title.FontWeight = FontWeight.SemiBold;
            title.TextWrapping = TextWrapping.Wrap;
            var header = new DockPanel();
            if (reading.Provider is IWarmupProvider)
            {
                var button = new Button
                {
                    Content = "Warm Up", FontSize = 11, Padding = new Thickness(7, 2),
                    MinHeight = 22
                };
                var tip = "Automatic warm-up is off. Open warm-up settings.";
                if (reading.NeedsWarmup(settings))
                {
                    button.Background = new SolidColorBrush(Color.Parse("#FFAD32"));
                    button.Foreground = new SolidColorBrush(Color.Parse("#321B00"));
                    tip = settings.CodexWarmup ? "Warm-up pending. Automatic warm-up is on." :
                        "Warm-up recommended. Open settings to review and send.";
                }
                else if (settings.CodexWarmup)
                {
                    button.Background = new SolidColorBrush(Color.Parse("#087865"));
                    button.Foreground = Brushes.White;
                    tip = "Automatic warm-up is on. Open warm-up settings.";
                }
                ToolTip.SetTip(button, tip);
                button.Click += (_, _) => WarmupRequested?.Invoke();
                DockPanel.SetDock(button, Dock.Right);
                header.Children.Add(button);
            }
            header.Children.Add(title);
            panel.Children.Add(header);
            if (reading.Status.Length > 0)
            {
                var status = Label(reading.Status.TrimStart(' ', '·'), 11, .85);
                status.TextWrapping = TextWrapping.Wrap;
                panel.Children.Add(status);
            }
            var pools = new StackPanel { Spacing = 10 };
            panel.Children.Add(pools);
            strip.Children.Add(panel);
            foreach (var pool in reading.Pools)
            {
                var column = new StackPanel { Spacing = 3 };
                var name = Label(pool.Name, 11, .78);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                ToolTip.SetTip(name, pool.Name);
                var caption = new DockPanel();
                var date = Label("—", 11, .85);
                var clock = Label("—", 11, .78);
                if (!reading.IsStale && pool.FrozenSeconds == null && pool.Reset is long reset && reset is > 0 and <= 253402300799)
                {
                    var local = DateTimeOffset.FromUnixTimeSeconds(reset).ToLocalTime();
                    date.Text = $"{local:MM-dd HH:mm}";
                    ToolTip.SetTip(date, $"Reset · {local:yyyy-MM-dd HH:mm:ss zzz}");
                    clocks.Add((clock, reset));
                }
                date.Margin = new Thickness(5, 0, 0, 0);
                DockPanel.SetDock(date, Dock.Right);
                caption.Children.Add(date);
                caption.Children.Add(name);
                column.Children.Add(caption);
                var line = new DockPanel();
                var percent = Label(pool.Percent, 17);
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

    static string FormatTime(long left) => left <= 0 ? "Pending" : left >= 86400
        ? $"{left / 86400}d {left / 3600 % 24:00}:{left / 60 % 60:00}"
        : $"{left / 3600:00}:{left / 60 % 60:00}:{left % 60:00}";
}
