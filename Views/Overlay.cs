using static AIQuota.Localization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace AIQuota;

sealed class Overlay : Window
{
    readonly StackPanel strip = new() { Width = 184, Spacing = 16 };
    readonly List<(TextBlock Text, long End)> clocks = [];
    const string ResetUrl = "https://aihot.news/codex-reset";
    readonly List<(Button Link, TextBlock Text, ResetNotice Notice)> announcements = [];
    readonly List<(TextBlock Text, Reading Reading, Pool[] Pools)> headers = [];
    readonly Dictionary<Reading, (string? Account, long? End, long? Frozen)> countdowns = [];
    static readonly IBrush RefreshLight = Brush.Parse("#007568"), RefreshDark = Brush.Parse("#54E3CD");
    static readonly IBrush Pending = Brush.Parse("#FFAD32"), Automatic = Brush.Parse("#087865");
    static readonly IBrush Warming = Brush.Parse("#4285E4"), WarmingDim = Brush.Parse("#2863B8");
    readonly List<Button> warmingButtons = [];
    readonly List<TextBlock> refreshingClocks = [];
    public event Action<Reading>? WarmupRequested;
    public event Action<Reading, UsagePeriod>? UsageRequested;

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
        pool.Reset is > 0 and <= 253402300799 ? pool.Reset : null;

    static long? FrozenTime(Pool pool)
    {
        // Reading rounds a full window to its exact duration before the fast recheck.
        if (pool.ResetPending && pool.FrozenSeconds != pool.WindowMinutes * 60L) return null;
        return pool.FrozenSeconds;
    }

    internal static long? NextReset(Pool[] pools, ResetNotice[]? notices = null, long now = 0)
    {
        long? next = null;
        void Consider(long? time)
        {
            if (time > now && (next == null || time < next)) next = time;
        }
        foreach (var pool in pools)
            if (FrozenTime(pool) == null) Consider(VisibleReset(pool));
        foreach (var notice in notices ?? [])
            if (!notice.Credit && notice.Observed == null && !notice.Expired && notice.Until.ToUnixTimeSeconds() > now &&
                (!notice.IsEstimated || notice.EstimatedStart != null || notice.EstimatedEnd != null))
                Consider(notice.TimeAt(now)?.ToUnixTimeSeconds());
        return next;
    }

    public void RenderData(IEnumerable<Reading> readings, Settings settings)
    {
        strip.Children.Clear();
        clocks.Clear();
        headers.Clear();
        warmingButtons.Clear();
        announcements.Clear();
        foreach (var reading in readings)
        {
            if (!reading.CliDetected)
            {
                countdowns.Remove(reading);
                continue;
            }
            var panel = new StackPanel { Spacing = 6 };
            AddHeader(settings, reading, panel);
            var notices = reading.ResetNotices;
            if (notices.Length > 0)
            {
                foreach (var notice in notices)
                {
                    var fontSize = notice.IsEstimated && Language == English ? 10 : 11;
                    var row = Label("", fontSize, .85);
                    row.TextWrapping = TextWrapping.NoWrap;
                    var link = RowButton(row);
                    ToolTip.SetTip(link, ResetUrl);
                    link.Click += (_, _) =>
                    {
                        try
                        {
                            var info = new System.Diagnostics.ProcessStartInfo(ResetUrl) { UseShellExecute = true };
                            System.Diagnostics.Process.Start(info)?.Dispose();
                        }
                        catch (Exception ex) { Log.Error("Open AIHOT", ex); }
                    };
                    announcements.Add((link, row, notice));
                    panel.Children.Add(link);
                }
            }
            if (reading.QuotaStatus.Length > 0)
            {
                var status = Label(TranslateStatus(reading.QuotaStatus).TrimStart(' ', '·'), 11, .85);
                status.TextWrapping = TextWrapping.Wrap;
                panel.Children.Add(status);
            }
            var pools = new StackPanel { Spacing = 10 };
            panel.Children.Add(pools);
            strip.Children.Add(panel);
            foreach (var pool in reading.DisplayPools)
            {
                AddPool(pool, reading, pools);
            }
        }
        if (strip.Children.Count == 0) strip.Children.Add(Label(T("CLI not found"), 11, .85));
        Tick();
    }

    private void AddHeader(Settings settings, Reading reading, StackPanel panel)
    {
        var title = Label(reading.Provider.DisplayName, 12);
        if (reading.Due > 0)
            ToolTip.SetTip(title, $"{T("Next check")} · {DateTimeOffset.FromUnixTimeSeconds(reading.Due).ToLocalTime():HH:mm:ss}");
        title.FontWeight = FontWeight.SemiBold;
        title.TextWrapping = TextWrapping.Wrap;
        var header = new DockPanel();
        if (reading.Provider is IWarmupProvider warmup)
        {
            var button = new Button
            {
                Content = T("Warm Up"), FontSize = 11, Padding = new Thickness(7, 2),
                MinHeight = 22
            };
            var tip = T("Automatic warm-up is off. Open warm-up settings.");
            var enabled = warmup.Profile.Read(settings).Enabled;
            if (reading.Warming)
            {
                warmingButtons.Add(button);
                button.Foreground = Brushes.White;
                tip = T("Warming up…");
            }
            else if (reading.NeedsWarmup(settings))
            {
                button.Background = Pending;
                button.Foreground = new SolidColorBrush(Color.Parse("#321B00"));
                tip = enabled ? T("Warm-up pending. Automatic warm-up is on.") :
                    T("Warm-up recommended. Open settings to review and send.");
            }
            else if (enabled)
            {
                button.Background = Automatic;
                button.Foreground = Brushes.White;
                tip = T("Automatic warm-up is on. Open warm-up settings.");
            }
            ToolTip.SetTip(button, tip);
            button.Click += (_, _) => WarmupRequested?.Invoke(reading);
            DockPanel.SetDock(button, Dock.Right);
            header.Children.Add(button);
        }
        header.Children.Add(title);
        var indicator = Label("", 11);
        indicator.Margin = new Thickness(5, 0, 0, 0);
        header.Children.Add(indicator);
        headers.Add((indicator, reading, reading.Provider.CountdownPools(reading.DisplayPools)));
        panel.Children.Add(header);
    }

    private void AddPool(Pool pool, Reading reading, StackPanel pools)
    {
        var column = new StackPanel { Spacing = 3 };
        var name = Label(PoolName(pool), 11, .78);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(name, PoolName(pool));
        var caption = new DockPanel();
        var date = Label("—", 11, .85);
        var clock = Label("—", 11, .78);
        if (VisibleReset(pool) is long reset)
        {
            var local = DateTimeOffset.FromUnixTimeSeconds(reset).ToLocalTime();
            date.Text = $"{local:MM-dd HH:mm}";
            ToolTip.SetTip(date, $"{T("Reset")} · {local:yyyy-MM-dd HH:mm:ss zzz}");
            if (!reading.IsStale)
            {
                if (FrozenTime(pool) is long remaining) clock.Text = FormatTime(remaining);
                else clocks.Add((clock, reset));
            }
        }
        date.Margin = new Thickness(5, 0, 0, 0);
        DockPanel.SetDock(date, Dock.Right);
        caption.Children.Add(date);
        caption.Children.Add(name);
        column.Children.Add(caption);
        var line = new DockPanel();
        var percent = Label(reading.Provider is AntigravityProvider
            ? $"{pool.Remaining:F2}%"
            : pool.Percent, 17);
        if (reading.DisplayPools != reading.Pools && !reading.Pools.Contains(pool))
            ToolTip.SetTip(percent, T("Local Codex snapshot · pending CLI confirmation"));
        percent.FontWeight = FontWeight.SemiBold;
        line.Children.Add(percent);
        clock.HorizontalAlignment = HorizontalAlignment.Right;
        line.Children.Add(clock);
        column.Children.Add(line);
        var brush = new SolidColorBrush(Color.Parse(pool.Remaining <= 10 ? "#E48149" :
            reading.Provider.AccentColor));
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
            var open = RowButton(row);
            open.Click += (_, _) => UsageRequested?.Invoke(reading, pool.WindowMinutes == QuotaRules.WeeklyMinutes
                ? UsagePeriod.Week : UsagePeriod.FiveHours);
            column.Children.Add(open);
        }
        pools.Children.Add(column);
    }

    static Button RowButton(Control row) => new()
    {
        Content = row, Padding = new Thickness(0), MinHeight = 0,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Background = Brushes.Transparent, BorderThickness = new Thickness(0),
        Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)
    };

    internal static string NoticeText(ResetNotice notice, long now)
    {
        if (notice.Credit) return T("Reset credit rollout reported");
        if (notice.Observed is { } observed && (observed.From ?? observed.Through) is { } timestamp)
        {
            var first = timestamp.ToLocalTime();
            var last = observed.Through?.ToLocalTime() ?? first;
            var time = first.ToString("HH:mm");
            if (first.Date != last.Date) time += $"–{last:MM-dd HH:mm}";
            else if (first.Hour != last.Hour || first.Minute != last.Minute) time += $"–{last:HH:mm}";
            return $"{T("AIHOT observed")} · {time}";
        }
        var local = notice.TimeAt(now)?.ToLocalTime();
        if (local == null)
            return notice.Expired ? $"{T("Global reset")} · {T("Expired")}" : T("Global reset · Time pending");
        var suffix = notice.Expired || local.Value.ToUnixTimeSeconds() <= now ? $" ({T("Expired")})" :
            !notice.IsEstimated ? "" :
            local == notice.EstimatedStart ? T(" (est. start)") :
            local == notice.EstimatedEnd ? T(" (est. end)") : T(" (unconfirmed)");
        return $"{T("Global reset")} · {local:MM-dd HH:mm}{suffix}";
    }

    public void Tick() => Tick(DateTimeOffset.UtcNow);

    internal void Pulse(long milliseconds)
    {
        if (refreshingClocks.Count == 0 && warmingButtons.Count == 0) return;
        var bright = milliseconds / 400 % 2 == 0;
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        foreach (var text in refreshingClocks)
        {
            text.Foreground = dark ? RefreshDark : RefreshLight;
            text.Opacity = bright ? 1 : .45;
        }
        foreach (var button in warmingButtons)
            button.Background = bright ? Warming : WarmingDim;
    }

    internal void Tick(DateTimeOffset utc)
    {
        long now = utc.ToUnixTimeSeconds();
        foreach (var (link, text, notice) in announcements)
        {
            link.IsVisible = text.IsVisible = notice.Until > utc;
            if (link.IsVisible) text.Text = NoticeText(notice, now);
        }
        refreshingClocks.Clear();
        foreach (var (text, reading, pools) in headers)
        {
            // Keep the same deadline across redraws, including the token scan after quota arrives.
            if (!reading.Busy || !countdowns.TryGetValue(reading, out var clock) ||
                clock.Account != reading.AccountKey || (clock.End ?? clock.Frozen) == null)
            {
                clock = reading.IsStale ? (reading.AccountKey, null, null) :
                    (reading.AccountKey, NextReset(pools, reading.ResetNotices, now), pools.Min(FrozenTime));
                countdowns[reading] = clock;
            }
            var remaining = clock.End - now ?? clock.Frozen;
            if (remaining is long seconds)
            {
                text.Text = seconds <= 0 ? "00:00:00" : FormatTime(seconds);
            }
            else text.Text = reading.Refreshing ? T("Refresh") : "";
            if (reading.Refreshing) refreshingClocks.Add(text);
        }
        Pulse(Environment.TickCount64);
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
        ? $"{left / 86400}{T("d")} {left / 3600 % 24:00}:{left / 60 % 60:00}:{left % 60:00}"
        : $"{left / 3600:00}:{left / 60 % 60:00}:{left % 60:00}";
}
