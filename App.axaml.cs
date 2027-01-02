using static AIQuota.Localization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AIQuota;

public partial class App : Application
{
    readonly Settings settings = State.Load();
    readonly Reading[] readings;
    public App()
    {
        readings = [
            new(new CodexProvider(), cliDetected: Cli.Resolve("codex") != null),
            new(new AntigravityProvider(), AntigravityProvider.HistoryKey, cliDetected: Cli.Resolve("agy") != null)
        ];
    }
    IEnumerable<Reading> DetectedReadings => readings.Where(r => r.CliDetected);
    readonly CancellationTokenSource stop = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    TrayIcon tray = null!;
    readonly Dictionary<Reading, WarmupWindow> warmupWindows = new();
    readonly SessionWatcher sessions = new();
    Task localUpdate = Task.CompletedTask;
    Task resetUpdate = Task.CompletedTask;
    readonly CodexResets resetFeed = new();
    readonly ResetAlerts resetAlerts = new();
    DateTimeOffset nextResetCheck;
    readonly Dictionary<Reading, UsageWindow> usageWindows = new();
    Reading Codex => readings.Single(r => r.Provider is CodexProvider);
    Overlay window = null!;
    bool quitting;
    UpdateWindow? updateWindow;
    readonly DispatcherTimer hover = new() { Interval = TimeSpan.FromMilliseconds(40) };
    readonly HoverState visibility = new();
    bool warmupVisible;
    byte? appliedAlpha;
    bool moving;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        Localization.Language = settings.Language;
        tray = new();
        ApplyTheme();
        window = new Overlay();
        window.WarmupRequested += ShowWarmup;
        window.UsageRequested += ShowUsage;
        foreach (var reading in readings)
            reading.WarmupChanged += () =>
            {
                if (quitting) return;
                UpdateWarmupUi();
                RenderOverlay();
            };
        Win32Properties.AddWndProcHookCallback(window, OnWindowMessage);
        hover.Tick += (_, _) =>
        {
            window.Pulse(Environment.TickCount64);
            UpdateHover();
        };
        if (settings.X is int x && settings.Y is int y) window.Position = new(x, y);
        window.SizeChanged += (_, _) => Dispatcher.UIThread.Post(Fit, DispatcherPriority.Background);
        RenderOverlay();
        window.Closing += (_, e) =>
        {
            if (quitting) return;
            e.Cancel = true;
            Toggle();
        };
        using var icon = AssetLoader.Open(new Uri("avares://AIQuota/quota.ico"));
        tray.Icon = new WindowIcon(icon);
        tray.ToolTipText = "AIQuota";
        tray.Clicked += (_, _) => Toggle();
        TrayIcon.SetIcons(this, new TrayIcons { tray });
        tray.IsVisible = true;
        if (!settings.Hidden) ShowQuota();
        Menu();
        timer.Tick += (_, _) =>
        {
            Refresh(false);
            if (window.IsVisible) window.Tick();
            CheckResetAlerts();
            if (resetUpdate.IsCompleted && DateTimeOffset.UtcNow >= nextResetCheck)
                resetUpdate = RefreshResetNotices();
            foreach (var (reading, dialog) in warmupWindows)
                if (reading.QuotaUnavailable) dialog.UpdateState();
            if (!Codex.Busy && localUpdate.IsCompleted && sessions.Drain() is { Length: > 0 } files)
                localUpdate = UpdateLocal(files);
        };
        timer.Start();
        resetUpdate = RefreshResetNotices();
        localUpdate = Codex.ReadTokens(settings, stop.Token);
        Refresh(true);
        desktop.Exit += (_, _) =>
        {
            stop.Cancel();
            sessions.Dispose();
            tray.Dispose();
        };
        base.OnFrameworkInitializationCompleted();
    }

    async Task RefreshResetNotices()
    {
        nextResetCheck = DateTimeOffset.UtcNow.AddMinutes(10);
        try
        {
            await resetFeed.Refresh(stop.Token);
            if (ReferenceEquals(Codex.ResetNotices, resetFeed.Notices)) return;
            Codex.ResetNotices = resetFeed.Notices;
            Log.Info($"AIHOT checkedAt={resetFeed.Snapshot?.CheckedAt:O} notices={Codex.ResetNotices.Length}", Log.Category.Codex);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            Log.Error("Codex reset feed", ex);
            return;
        }
        if (!quitting)
        {
            CheckResetAlerts();
            RenderOverlay();
        }
    }

    void CheckResetAlerts()
    {
        if (quitting || resetFeed.Snapshot == null) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var (title, notice) in resetAlerts.Changes(resetFeed.Notices, now))
        {
            try
            {
                Log.Info($"AIHOT notification {title} round={notice.Round}", Log.Category.Codex);
                WindowsPlatform.Notify(settings, $"Codex · {T(title)}", Overlay.NoticeText(notice, now.ToUnixTimeSeconds()));
            }
            catch (Exception ex) { Log.Error("AIHOT notification", ex); }
        }
    }

    void Toggle()
    {
        if (window.IsVisible) HideQuota();
        else ShowQuota();
        settings.Hidden = !window.IsVisible;
        State.Save(settings);
        Menu();
    }

    void HideQuota()
    {
        hover.Stop();
        window.Hide();
    }

    void ShowQuota()
    {
        if (quitting) return;
        visibility.Sample(null, 0);
        appliedAlpha = null;
        window.Tick();
        window.Show();
        Fit();
        UpdateHover();
        hover.Start();
    }

    internal sealed class HoverState
    {
        PixelPoint? lastPosition;
        long stationarySince;
        bool interactive;

        public byte Sample(PixelPoint? position, long now, bool warmup = false)
        {
            if (warmup || position is null)
            {
                lastPosition = null;
                interactive = false;
                return warmup ? (byte)255 : (byte)153;
            }
            if (interactive) return 255;
            if (position != lastPosition)
            {
                lastPosition = position;
                stationarySince = now;
            }
            interactive = now - stationarySince >= 800;
            return interactive ? (byte)255 : (byte)0;
        }
    }

    void UpdateHover()
    {
        if (moving || !window.IsVisible || window.TryGetPlatformHandle() is not { } handle) return;
        var bounds = new PixelRect(window.Position, PixelSize.FromSize(window.Bounds.Size, window.RenderScaling));
        var cursor = WindowsPlatform.CursorPosition();
        var alpha = visibility.Sample(bounds.Contains(cursor) ? cursor : null, Environment.TickCount64, warmupVisible);
        if (alpha != appliedAlpha && WindowsPlatform.SetOverlayAlpha(handle.Handle, alpha))
            appliedAlpha = alpha;
    }

    unsafe nint OnWindowMessage(nint hwnd, uint msg, nint wParam, nint lParam, ref bool handled)
    {
        const uint WM_MOVING = 0x0216, WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232;
        if (msg == WM_ENTERSIZEMOVE) moving = true;
        if (msg == WM_MOVING && lParam != 0)
        {
            var rect = (int*)lParam;
            var bounds = new PixelRect(rect[0], rect[1], rect[2] - rect[0], rect[3] - rect[1]);
            if (window.Screens.ScreenFromBounds(bounds) is not { } screen) return 0;
            var snapped = SnapMoving(bounds, screen.WorkingArea, screen.Scaling);
            rect[0] = snapped.X;
            rect[1] = snapped.Y;
            rect[2] = snapped.Right;
            rect[3] = snapped.Bottom;
            handled = true;
            return 1;
        }
        if (msg == WM_EXITSIZEMOVE) Dispatcher.UIThread.Post(() =>
        {
            moving = false;
            Place(true);
            State.Save(settings);
            UpdateHover();
        });
        return 0;
    }

    void Fit() => Place(false);

    void Place(bool afterDrag)
    {
        if (moving || !window.IsVisible) return;
        var screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
        if (screen == null) return;
        var area = screen.WorkingArea;
        window.MaxHeight = area.Height / screen.Scaling;
        var size = PixelSize.FromSize(window.Bounds.Size, window.RenderScaling);
        if (size.Width <= 0 || size.Height <= 0) return;
        var right = Math.Max(area.X, area.Right - size.Width);
        var bottom = Math.Max(area.Y, area.Bottom - size.Height);
        var position = new PixelPoint(
            !afterDrag && settings.DockRight ? right : Math.Clamp(window.Position.X, area.X, right),
            !afterDrag && settings.DockBottom ? bottom : Math.Clamp(window.Position.Y, area.Y, bottom));
        if (afterDrag)
        {
            settings.DockRight = position.X == right && right > area.X;
            settings.DockBottom = position.Y == bottom && bottom > area.Y;
        }
        if (window.Position != position) window.Position = position;
        settings.X = position.X;
        settings.Y = position.Y;
    }

    internal static PixelRect SnapMoving(PixelRect bounds, PixelRect area, double scale)
    {
        var threshold = (int)Math.Round(12 * scale);
        int Snap(int value, int start, int end)
        {
            var near = Math.Abs(value - start) <= Math.Abs(value - end) ? start : end;
            return Math.Abs(value - near) <= threshold ? near : value;
        }
        return new(Snap(bounds.X, area.X, area.Right - bounds.Width),
            Snap(bounds.Y, area.Y, area.Bottom - bounds.Height), bounds.Width, bounds.Height);
    }

    void ApplyTheme() => RequestedThemeVariant = settings.Theme switch
    {
        "Dark" => ThemeVariant.Dark, "Light" => ThemeVariant.Light, _ => ThemeVariant.Default
    };

    void Menu()
    {
        var menu = new NativeMenu();
        void Add(string title, Action action, bool? check = null, NativeMenu? parent = null)
        {
            var item = new NativeMenuItem(title);
            if (check is bool value)
            {
                item.ToggleType = MenuItemToggleType.CheckBox;
                item.IsChecked = value;
            }
            item.Click += (_, _) =>
            {
                action();
                if (quitting) return;
                State.Save(settings);
                Dispatcher.UIThread.Post(Menu);
            };
            (parent ?? menu).Items.Add(item);
        }
        var toggle = new NativeMenuItem(window.IsVisible ? T("Hide Quota") : T("Show Quota"));
        toggle.Click += (_, _) => Toggle();
        menu.Items.Add(toggle);
        var languages = new NativeMenu();
        Add("English", () => ChangeLanguage(English), settings.Language == English, languages);
        Add("简体中文", () => ChangeLanguage(Chinese), settings.Language == Chinese, languages);
        menu.Items.Add(new NativeMenuItem(T("Language")) { Menu = languages });
        var themes = new NativeMenu();
        foreach (var theme in new[] { "System", "Light", "Dark" })
            Add(theme == "System" ? T("Use System Setting") : T(theme), () => { settings.Theme = theme; ApplyTheme(); },
                settings.Theme == theme, themes);
        menu.Items.Add(new NativeMenuItem(T("Theme")) { Menu = themes });
        menu.Items.Add(new NativeMenuItemSeparator());
        foreach (var reading in DetectedReadings)
            if (reading.Provider is IWarmupProvider warmup)
                Add(T(warmup.Profile.Title + "…"), () => ShowWarmup(reading));
        Add(T("Quota Reset Notifications"), () => settings.Toast = !settings.Toast, settings.Toast);
        Add(T("Notification Sound"), () => settings.Sound = !settings.Sound, settings.Sound);
        var startup = WindowsPlatform.Startup;
        Add(T("Run at Startup"), () =>
        {
            try { WindowsPlatform.Startup = !startup; Log.Info($"Startup enabled={!startup}"); }
            catch (Exception ex) { Log.Error("Startup change", ex); tray.ToolTipText = T("AIQuota · Could not change startup setting"); }
        }, startup);
        menu.Items.Add(new NativeMenuItemSeparator());
        Add(T("Refresh Now"), () => Refresh(true));
        foreach (var reading in DetectedReadings)
            Add(reading.Provider.DisplayName + " " + T("Usage history…"), () => ShowUsage(reading, UsagePeriod.Day));
        Add(T("Check for Updates…"), ShowUpdates);
        Add(T("Exit"), Exit);
        tray.Menu = menu;
    }

    void ShowUpdates()
    {
        if (quitting) return;
        if (updateWindow != null)
        {
            updateWindow.WindowState = WindowState.Normal;
            updateWindow.Activate();
            return;
        }
        updateWindow = new UpdateWindow(Exit);
        updateWindow.Closed += (_, _) => updateWindow = null;
        updateWindow.Show();
    }

    void ChangeLanguage(string language)
    {
        if (settings.Language == language) return;
        Localization.Language = settings.Language = language;
        RenderOverlay();
        UpdateWarmupUi();
        foreach (var (reading, dialog) in warmupWindows.ToArray())
        {
            dialog.Close();
            ShowWarmup(reading);
        }
        foreach (var (reading, dialog) in usageWindows.ToArray())
        {
            var period = dialog.Period;
            dialog.Close();
            ShowUsage(reading, period);
        }
    }

    void ShowUsage(Reading reading, UsagePeriod period)
    {
        if (quitting) return;
        if (usageWindows.TryGetValue(reading, out var dialog))
        {
            dialog.SelectPeriod(period);
            if (dialog.WindowState == WindowState.Minimized) dialog.WindowState = WindowState.Normal;
            dialog.Activate();
            return;
        }
        var source = reading.CreateUsageSource();
        dialog = new UsageWindow(period, source);
        if (source.CanRebuild)
            dialog.Rebuilt += async () =>
            {
                await reading.ReadTokens(settings, stop.Token, []);
                if (!quitting) RenderOverlay();
            };
        usageWindows.Add(reading, dialog);
        dialog.Closed += (_, _) => usageWindows.Remove(reading);
        dialog.Show();
    }

    void Refresh(bool force)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var reading in readings)
            if (!reading.Busy && (force || now >= reading.Due))
            {
                reading.Running = Update(reading);
            }
            else if (force) Log.Info($"{reading.Provider.Name} refresh skipped, busy", reading.LogCategory);
    }

    void RenderOverlay()
    {
        window.RenderData(readings, settings);
        var pending = DetectedReadings.Any(r => r.Warming || r.NeedsWarmup(settings));
        if (pending == warmupVisible || quitting) return;
        warmupVisible = pending;
        if (settings.Hidden)
        {
            if (pending) ShowQuota();
            else HideQuota();
            Menu();
        }
        else UpdateHover();
    }

    void UpdateWarmupUi()
    {
        foreach (var dialog in warmupWindows.Values) dialog.UpdateState();
        string Status(Reading reading)
        {
            var detail = reading.SuggestWarmup(settings) ? T("Warm-up recommended.") :
                TranslateStatus(reading.QuotaStatus).TrimStart(' ', '·');
            return reading.Provider.DisplayName + (detail.Length == 0 ? "" : " · " + detail);
        }
        tray.ToolTipText = string.Join("\n", DetectedReadings.Select(Status).Prepend("AIQuota"));
    }

    bool SaveWarmup(Settings preferences)
    {
        using var scope = new Log.Scope(Log.Category.Warmup);
        if (!State.Save(preferences)) return false;
        RenderOverlay();
        UpdateWarmupUi();
        return true;
    }

    void ShowWarmup(Reading reading)
    {
        if (quitting) return;
        if (warmupWindows.TryGetValue(reading, out var dialog))
        {
            dialog.WindowState = WindowState.Normal;
            dialog.Activate();
            return;
        }
        dialog = new WarmupWindow(settings, reading, SaveWarmup, options =>
        {
            if (!quitting) reading.StartManualWarmup(settings, stop.Token, options);
        });
        warmupWindows.Add(reading, dialog);
        dialog.Closed += (_, _) => warmupWindows.Remove(reading);
        dialog.Show();
    }

    async Task UpdateLocal(string[] files)
    {
        if (await Codex.ReadTokens(settings, stop.Token, files) && !quitting)
            RenderOverlay();
    }

    async Task Update(Reading reading)
    {
        if (reading == Codex) sessions.Start(Codex.SessionHome);
        var detected = reading.CliDetected;
        var refresh = reading.Refresh(settings, stop.Token, RenderOverlay);
        RenderOverlay();
        await refresh;
        if (quitting) return;
        if (detected != reading.CliDetected) Menu();
        UpdateWarmupUi();
        RenderOverlay();
        Dispatcher.UIThread.Post(Fit, DispatcherPriority.Background);
    }

    async void Exit()
    {
        if (quitting) return;
        quitting = true;
        updateWindow?.Close();
        timer.Stop();
        hover.Stop();
        foreach (var dialog in warmupWindows.Values.ToArray()) dialog.Close();
        foreach (var dialog in usageWindows.Values.ToArray()) dialog.Close();
        window.Hide();
        stop.Cancel();
        sessions.Dispose();
        await Task.WhenAll(readings.Select(r => r.Running ?? Task.CompletedTask)
            .Concat(readings.Select(r => r.ManualWarmup)).Append(localUpdate));
        State.Save(settings);
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown();
    }
}
