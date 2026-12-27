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
    readonly Reading[] readings = [new(new CodexProvider()), new(new AntigravityProvider())];
    readonly CancellationTokenSource stop = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    TrayIcon tray = null!;
    WarmupWindow? preview;
    Reading Codex => readings.Single(r => r.Provider is IWarmupProvider);
    Overlay window = null!;
    bool quitting;
    readonly DispatcherTimer hover = new() { Interval = TimeSpan.FromMilliseconds(40) };
    readonly HoverState visibility = new();
    byte? appliedAlpha;
    bool moving;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        tray = new();
        ApplyTheme();
        window = new Overlay();
        window.WarmupRequested += WarmUp;
        Codex.WarmupChanged += () =>
        {
            if (quitting) return;
            preview?.UpdateState();
            tray.ToolTipText = "AIQuota · " + (Codex.WarmupProgress ?? "Codex" + Codex.Status);
            RenderOverlay();
        };
        Win32Properties.AddWndProcHookCallback(window, OnWindowMessage);
        hover.Tick += (_, _) => UpdateHover();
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
        Menu();
        if (!settings.Hidden) ShowQuota();
        timer.Tick += (_, _) =>
        {
            if (window.IsVisible) window.Tick();
            Refresh(false);
        };
        timer.Start();
        Refresh(true);
        desktop.Exit += (_, _) =>
        {
            stop.Cancel();
            tray.Dispose();
        };
        base.OnFrameworkInitializationCompleted();
    }

    void Toggle()
    {
        if (window.IsVisible)
        {
            hover.Stop();
            window.Hide();
        }
        else ShowQuota();
        settings.Hidden = !window.IsVisible;
        State.Save(settings);
        Menu();
    }

    void ShowQuota()
    {
        if (quitting) return;
        visibility.Sample(false, 0);
        appliedAlpha = null;
        window.Tick();
        window.Show();
        Fit();
        UpdateHover();
        hover.Start();
    }

    internal sealed class HoverState
    {
        long? entered;
        public byte Sample(bool inside, long now)
        {
            if (!inside)
            {
                entered = null;
                return 153;
            }
            entered ??= now;
            return now - entered.Value >= 3000 ? (byte)255 : (byte)0;
        }
    }

    void UpdateHover()
    {
        if (moving || !window.IsVisible || window.TryGetPlatformHandle() is not { } handle) return;
        var bounds = new PixelRect(window.Position, PixelSize.FromSize(window.Bounds.Size, window.RenderScaling));
        var alpha = visibility.Sample(bounds.Contains(WindowsPlatform.CursorPosition()), Environment.TickCount64);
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
        Add(settings.Hidden ? "Show Quota" : "Hide Quota", Toggle);
        var themes = new NativeMenu();
        foreach (var theme in new[] { "System", "Light", "Dark" })
            Add(theme == "System" ? "Use System Setting" : theme, () => { settings.Theme = theme; ApplyTheme(); },
                settings.Theme == theme, themes);
        menu.Items.Add(new NativeMenuItem("Theme") { Menu = themes });
        menu.Items.Add(new NativeMenuItemSeparator());
        Add("Codex Warm-Up…", WarmUp);
        Add("Quota Reset Notifications", () => settings.Toast = !settings.Toast, settings.Toast);
        Add("Notification Sound", () => settings.Sound = !settings.Sound, settings.Sound);
        var startup = WindowsPlatform.Startup;
        Add("Run at Startup", () =>
        {
            try { WindowsPlatform.Startup = !startup; }
            catch (Exception) { tray.ToolTipText = "AIQuota · Could not change startup setting"; }
        }, startup);
        menu.Items.Add(new NativeMenuItemSeparator());
        Add("Refresh Now", () => Refresh(true));
        Add("Exit", Exit);
        tray.Menu = menu;
    }

    void Refresh(bool force)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var reading in readings)
            if (!reading.Busy && (force || now >= reading.Due))
                reading.Running = Update(reading);
    }

    void RenderOverlay() => window.RenderData(readings, settings);

    bool SaveWarmup(Settings preferences)
    {
        if (!State.Save(preferences)) return false;
        RenderOverlay();
        tray.ToolTipText = Codex.SuggestWarmup(settings) ? "AIQuota · Codex warm-up recommended" :
            "AIQuota · Codex" + Codex.Status;
        return true;
    }

    void WarmUp()
    {
        if (quitting) return;
        if (preview != null)
        {
            preview.WindowState = WindowState.Normal;
            preview.Activate();
            return;
        }
        preview = new WarmupWindow(settings, Codex, SaveWarmup,
            options => Codex.Running = Update(Codex, options));
        preview.Closed += (_, _) => preview = null;
        preview.Show();
    }

    async Task Update(Reading reading, WarmupOptions? options = null)
    {
        reading.Busy = true;
        var task = options != null ? reading.WarmUpNow(settings, stop.Token, State.Save, options) : reading.Refresh(settings, stop.Token);
        if (reading == Codex) preview?.UpdateState();
        await task;
        reading.Busy = false;
        if (quitting) return;
        if (reading == Codex)
        {
            preview?.UpdateState();
            tray.ToolTipText = Codex.SuggestWarmup(settings) ? "AIQuota · Codex warm-up recommended" :
                "AIQuota · Codex" + reading.Status;
        }
        RenderOverlay();
        Dispatcher.UIThread.Post(Fit, DispatcherPriority.Background);
    }

    async void Exit()
    {
        if (quitting) return;
        quitting = true;
        timer.Stop();
        hover.Stop();
        preview?.Close();
        window.Hide();
        stop.Cancel();
        await Task.WhenAll(readings.Select(r => r.Running ?? Task.CompletedTask));
        State.Save(settings);
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown();
    }
}
