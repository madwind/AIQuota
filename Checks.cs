#if DEBUG
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;

namespace AIQuota;

static class Checks
{
    sealed class FeedHandler : HttpMessageHandler
    {
        public string Status = """{"revision":"a"}""";
        public string Recent = "";
        public int Downloads;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var recent = request.RequestUri!.AbsolutePath == "/recent";
            if (recent) Downloads++;
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent(recent ? Recent : Status)
            });
        }
    }

    static void CheckAppUpdate(Action<bool, string?> check)
    {
        using var buffer = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, true))
            foreach (var file in new[] { "AIQuota.exe", "libHarfBuzzSharp.dll", "libSkiaSharp.dll", "e_sqlite3.dll", "extra" })
            {
                using var stream = zip.CreateEntry(file).Open();
                stream.WriteByte(42);
            }
        var bytes = buffer.ToArray();
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        using var json = JsonDocument.Parse($$"""
            {"tag_name":"v0.3.10","assets":[{"name":"AIQuota-win-x64.zip","digest":"sha256:{{hash}}"}]}
            """);
        var release = json.RootElement;
        check(AppUpdate.Parse(release, new(0, 3, 10)) == null, "same version");
        check(AppUpdate.Parse(release, new(0, 4, 0)) == null, "no downgrade");
        var update = AppUpdate.Parse(release, new(0, 3, 9))!;
        var folder = Directory.CreateTempSubdirectory("AIQuota-update-test-");
        try
        {
            try { update.Extract([0], folder.FullName); throw new InvalidOperationException("Bad digest accepted"); }
            catch (InvalidDataException ex) when (ex.Message == "Update checksum mismatch") { }
            update.Extract(bytes, folder.FullName);
            check(folder.GetFiles().Length == 4 && !File.Exists(Path.Combine(folder.FullName, "extra")), "package files");
        }
        finally { folder.Delete(true); }
    }

    static async Task CheckResetFeed(Action<bool, string?> check)
    {
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
        var future = now.AddHours(1);
        var handler = new FeedHandler();
        using var client = new HttpClient(handler) { BaseAddress = new("https://example.invalid/") };
        var feed = new CodexResets(client);
        string Snapshot(string revision, string phase, DateTimeOffset checkedAt) => $$$"""
            {"revision":"{{{revision}}}","checkedAt":"{{{checkedAt:O}}}","historyFrom":"{{{now.AddDays(-7):O}}}","events":[
              {"id":"one","url":"source","type":"direct_reset","updatedAt":"{{{now:O}}}",
               "presentation":{"phase":"announced","timeInferred":false,"expired":false},
               "schedule":{"precision":"exact","from":"{{{future:O}}}"}},
              {"id":"two","url":"source","type":"direct_reset","updatedAt":"{{{now:O}}}",
               "presentation":{"phase":"in_progress","expired":true},
               "schedule":{"precision":"deadline","through":"{{{now:O}}}"}},
              {"id":"card","url":"source","type":"reset_credit","updatedAt":"{{{now:O}}}",
               "presentation":{"phase":"{{{phase}}}"}},
              {"id":"old","url":"source","type":"direct_reset","updatedAt":"{{{now.AddDays(-3):O}}}",
               "presentation":{"phase":"announced"},"schedule":null}]}
            """;
        handler.Recent = Snapshot("a", "announced", now.AddMinutes(-1));
        await feed.Refresh(default);
        var initial = feed.Notices;
        var alerts = new ResetAlerts();
        check(!alerts.Changes(initial, now).Any(), "silent startup");
        check(initial.Length == 2 && Overlay.NextReset([], initial) == future.ToUnixTimeSeconds(), "exact countdown");
        var events = feed.Snapshot!.Events;
        check(events[0].ConfirmedTime?.Offset == now.Offset && events[0].UnconfirmedTime == null, "offset");
        check(events[1].ConfirmedTime == null && events[1].UnconfirmedTime == now &&
            initial[1].TargetTime == now && initial[1].Until == now.AddHours(1) &&
            events[1].Presentation?.Phase == "in_progress", "expired deadline");
        check(events[3].ConfirmedTime == null && events[3].UnconfirmedTime == null, "missing schedule");
        foreach (var precision in new[] { "date", "window", "approximate", "exact" })
        {
            var item = events[1] with { Schedule = new(precision, now, future) };
            check(item.ConfirmedTime == null && item.UnconfirmedTime == future, precision);
        }
        await feed.Refresh(default);
        check(handler.Downloads == 1, "unchanged revision");
        handler.Status = """{"revision":"b"}""";
        await feed.Refresh(default);
        check(handler.Downloads == 2 && initial == feed.Notices, "mismatched revision");
        handler.Recent = """{"revision":"b"}""";
        try { await feed.Refresh(default); throw new InvalidOperationException("Accepted incomplete response"); }
        catch (JsonException) { }
        check(initial == feed.Notices, "retain previous snapshot");
        handler.Recent = Snapshot("b", "received", now);
        await feed.Refresh(default);
        check(feed.Notices.Count(n => n.Credit) == 1, "public credit");
        check(alerts.Changes(feed.Notices, now).Single().Title == "Public reset credit rollout", "credit alert");
        check(!alerts.Changes(feed.Notices, now).Any(), "no repeated credit alert");
        handler.Status = """{"revision":"c"}""";
        handler.Recent = Snapshot("c", "completed", now);
        await feed.Refresh(default);
        check(!feed.Notices.Any(n => n.Credit), "duplicate credit");
        check(!alerts.Changes(feed.Notices, now).Any(), "silent credit removal");

        var window = new ResetNotice(future, true, EstimatedStart: future, EstimatedEnd: future.AddHours(1), Round: "new");
        check(alerts.Changes([window], now).Single().Title == "Global reset announced", "announcement alert");
        check(alerts.Changes([window], future).Single().Title == "Global reset time updated", "window start");
        var exact = new ResetNotice(future.AddHours(1), false, Round: window.Round);
        check(alerts.Changes([exact], future).Single().Title == "Global reset time confirmed", "confirmation alert");
        exact = exact with { TargetTime = future.AddMinutes(10) };
        check(alerts.Changes([exact], future).Single().Title == "Global reset time updated", "changed deadline");
        var deadline = exact.TargetTime!.Value;
        check(alerts.Changes([exact], deadline).Single().Title == "Global reset notice expired", "local expiry");
        check(!alerts.Changes([exact with { Expired = true }], deadline).Any(), "no duplicate server expiry");
        var observed = new ResetNotice(null, false, Observed: new(deadline, deadline), Round: window.Round);
        check(alerts.Changes([observed], deadline).Single().Title == "Global reset observed", "receipt alert");
        check(!alerts.Changes([observed with { ValidUntil = deadline.AddHours(1) }], deadline).Any(), "same receipt");
    }

    public static void CheckOverlay()
    {
        AppBuilder.Configure<Application>().UseWin32().UseSkia().UseHarfBuzz().SetupWithoutStarting();
        var usageWindow = new UsageWindow(UsagePeriod.FiveHours, new Reading(new CodexProvider()).CreateUsageSource());
        var actions = usageWindow.GetLogicalDescendants().OfType<Button>().ToArray();
        var rebuildButton = actions.Single(b => Equals(b.Content, "Rebuild…"));
        var cancelRebuild = actions.Single(b => Equals(b.Content, "Cancel"));
        rebuildButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if (cancelRebuild.Parent is not DockPanel { IsVisible: true } prompt)
            throw new InvalidOperationException("Expected rebuild confirmation");
        cancelRebuild.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if (prompt.IsVisible) throw new InvalidOperationException("Could not cancel rebuild");
        usageWindow.RenderRows([new(DateTime.Today, DateTime.Today.AddHours(3), new(120, 100, 55, 20, 1), 64, true)]);
        var usageLabels = usageWindow.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
        if (!usageLabels.Contains("64%") || !usageLabels.Any(t => t?.Contains("Early?") == true))
            throw new InvalidOperationException("Missing usage history details");
        usageWindow.Close();
        var agyUsage = new UsageWindow(UsagePeriod.Week, new Reading(new AntigravityProvider()).CreateUsageSource());
        agyUsage.RenderRows([new(DateTime.Today.AddDays(-6), DateTime.Today.AddDays(1), new(402, 400, 0, 2, 0))]);
        if (!agyUsage.Title!.Contains("Antigravity") ||
            agyUsage.GetLogicalDescendants().OfType<Button>().Any(b => b.IsVisible && Equals(b.Content, "Rebuild…")))
            throw new InvalidOperationException("Invalid Antigravity usage window");
        agyUsage.Close();
        var overlay = new Overlay();
        Reading[] readings = [new(new CodexProvider()), new(new AntigravityProvider())];
        var missingCodex = new Reading(new CodexProvider(), cliDetected: false);
        var missingAgy = new Reading(new AntigravityProvider(), cliDetected: false);
        overlay.RenderData([missingCodex, missingAgy], new Settings());
        if (overlay.GetLogicalDescendants().OfType<TextBlock>().Single().Text != "CLI not found" ||
            overlay.GetLogicalDescendants().OfType<Button>().Any())
            throw new InvalidOperationException("Expected a single missing CLI message");
        foreach (var visible in readings)
        {
            overlay.RenderData([missingCodex, visible, missingAgy], new Settings());
            var labels = overlay.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
            if (!labels.Contains(visible.Provider.DisplayName) || labels.Contains("CLI not found") ||
                overlay.GetLogicalDescendants().OfType<Button>().Count(b => Equals(b.Content, "Warm Up")) != 1)
                throw new InvalidOperationException("Expected controls only for the detected CLI");
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var rollover = new Reading(new CodexProvider());
        TextBlock Countdown() => ((DockPanel)overlay.GetLogicalDescendants().OfType<TextBlock>()
            .Single(t => t.Text == "Codex").Parent!).Children.OfType<TextBlock>().Last();
        rollover.Refreshing = true;
        overlay.RenderData([rollover], new Settings());
        if (Countdown().Text != "Refresh") throw new InvalidOperationException("Missing initial refresh label");
        Pool weekly = new("codex/secondary/7d", "7d", 80, now + 400000, 10080);
        rollover.UpdatePools([new("codex/primary/5h", "5h", 50, now + 60, 300), weekly], now);
        overlay.RenderData([rollover], new Settings());
        overlay.Tick(DateTimeOffset.FromUnixTimeSeconds(now + 59));
        if (Countdown().Text != "00:00:01") throw new InvalidOperationException("Missing short countdown");
        foreach (var (theme, color) in new[] { (ThemeVariant.Light, "#007568"), (ThemeVariant.Dark, "#54E3CD") })
        {
            overlay.RequestedThemeVariant = theme;
            overlay.Pulse(0);
            if (Countdown().Background != null || Countdown().Opacity != 1 ||
                (Countdown().Foreground as ISolidColorBrush)?.Color != Color.Parse(color))
                throw new InvalidOperationException("Missing refresh highlight");
            overlay.Pulse(400);
            if (Countdown().Background != null || Countdown().Opacity >= .5 ||
                (Countdown().Foreground as ISolidColorBrush)?.Color != Color.Parse(color))
                throw new InvalidOperationException("Missing refresh text phase");
        }
        overlay.RequestedThemeVariant = ThemeVariant.Light;
        rollover.UpdatePools([weekly], now + 60);
        overlay.RenderData([rollover], new Settings());
        overlay.Tick(DateTimeOffset.FromUnixTimeSeconds(now + 60));
        overlay.Pulse(800);
        if (Countdown().Text != "00:00:00" || Countdown().Background != null)
            throw new InvalidOperationException("Refresh switched to weekly or stopped blinking");
        rollover.Refreshing = false;
        overlay.RenderData([rollover], new Settings());
        overlay.Pulse(800);
        if (Countdown().Text?.Contains('d') != true || Countdown().Background != null)
            throw new InvalidOperationException("Weekly countdown did not resume");
        readings[0].UseAccount(new Settings(), "test");
        readings[0].UpdatePools([new("codex/primary/5h", "5h", 100, now + 17960, 300)], now - 40);
        readings[0].UpdatePools([new("codex/primary/5h", "5h", 100, now + 17970, 300)], now - 30);
        readings[0].Refreshing = true;
        overlay.RenderData(readings, new Settings());
        Reading? requested = null;
        overlay.WarmupRequested += reading => requested = reading;
        var buttons = overlay.GetLogicalDescendants().OfType<Button>().Where(b => Equals(b.Content, "Warm Up")).ToArray();
        if (buttons.Length != 2 || !overlay.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "Antigravity"))
            throw new InvalidOperationException("Missing Antigravity controls");
        buttons[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if (requested != readings[1]) throw new InvalidOperationException("Wrong warm-up provider");
        overlay.Pulse(0);
        if (Countdown().Text != "05:00:00" || Countdown().Background != null)
            throw new InvalidOperationException("Expected frozen countdown while refreshing");
        Localization.Language = Localization.Chinese;
        var target = DateTimeOffset.UtcNow.AddHours(1);
        readings[0].ResetNotices = [new(target, false), new(target.AddHours(1), true)];
        overlay.RenderData(readings, new Settings());
        if (overlay.GetLogicalDescendants().OfType<TextBlock>().Count(t =>
                t.IsVisible && t.Text?.StartsWith("全局重置 · ") == true) != 2)
            throw new InvalidOperationException("Expected both reset notices");
        var scheduled = overlay.GetLogicalDescendants().OfType<TextBlock>()
            .Single(t => t.Text == $"全局重置 · {target.ToLocalTime():MM-dd HH:mm}");
        scheduled.Measure(Size.Infinity);
        if (!scheduled.IsVisible || scheduled.TextWrapping != TextWrapping.NoWrap || scheduled.DesiredSize.Width > 184)
            throw new InvalidOperationException("Incorrect scheduled reset");
        var elapsed = DateTimeOffset.UtcNow.AddMinutes(-1);
        readings[0].ResetNotices = [new(elapsed, true), new(target, false)];
        overlay.RenderData(readings, new Settings());
        if (!overlay.GetLogicalDescendants().OfType<TextBlock>().Any(t =>
            t.IsVisible && t.Text == $"全局重置 · {elapsed.ToLocalTime():MM-dd HH:mm} (已过期)"))
            throw new InvalidOperationException("Missing expired reset time");
        readings[0].ResetNotices = [new(elapsed.AddHours(-1), true), new(target, false)];
        overlay.RenderData(readings, new Settings());
        if (overlay.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.IsVisible && t.Text?.StartsWith("全局重置 · ") == true).Text != scheduled.Text)
            throw new InvalidOperationException("Expired watch still visible");
        readings[0].ResetNotices = [new(target, true)];
        overlay.RenderData(readings, new Settings());
        var translated = overlay.GetLogicalDescendants().ToArray();
        var watch = translated.OfType<TextBlock>().Single(t =>
            t.Text == $"全局重置 · {target.ToLocalTime():MM-dd HH:mm}（未确认）");
        watch.Measure(Size.Infinity);
        if (!watch.IsVisible || watch.TextWrapping != TextWrapping.NoWrap || watch.DesiredSize.Width > 184)
            throw new InvalidOperationException("Incorrect watch expiry display");
        if (!translated.OfType<Button>().Any(b => Equals(b.Content, "预热")) ||
            translated.OfType<TextBlock>().Any(t => t.Text == "刷新") ||
            !translated.OfType<TextBlock>().Any(t => t.Text == "5 小时") ||
            Localization.TranslateStatus(" · Skipped · Save failed") != " · 已跳过 · 保存失败")
            throw new InvalidOperationException("Chinese quota display failed");
        Localization.Language = Localization.English;
        readings[0].ResetNotices = [new(target, true)];
        overlay.RenderData(readings, new Settings());
        var englishWatch = overlay.GetLogicalDescendants().OfType<TextBlock>()
            .Single(t => t.Text?.EndsWith("(unconfirmed)") == true);
        englishWatch.Measure(Size.Infinity);
        if (englishWatch.DesiredSize.Width > 184)
            throw new InvalidOperationException($"Watch width {englishWatch.DesiredSize.Width}");
        readings[0].ResetNotices = [];
        readings[0].Refreshing = false;
        foreach (var (enabled, pending) in new[] { (false, true), (true, true), (true, false), (false, false) })
        {
            overlay.RenderData(readings, new Settings { Warmups = { ["codex"] = new(enabled) }, WarmupUntil = pending ? 0 : now + 60 });
            var labels = overlay.GetLogicalDescendants().OfType<TextBlock>();
            if (labels.Any(t => t.Text is "Refresh" or "Refreshing…")) throw new InvalidOperationException("Stale refresh indicator");
            var button = overlay.GetLogicalDescendants().OfType<Button>().First(b => Equals(b.Content, "Warm Up"));
            var color = (button.Background as ISolidColorBrush)?.Color;
            if (pending ? color != Color.Parse("#FFAD32") :
                enabled ? color != Color.Parse("#087865") : color == Color.Parse("#087865") || color == Color.Parse("#FFAD32"))
                throw new InvalidOperationException("Incorrect warm-up button color");
            overlay.Tick();
            if (labels.Count(t => t.Text == "05:00:00") != 2 ||
                !labels.Any(t => t.Text == $"{DateTimeOffset.FromUnixTimeSeconds(now + 17970).ToLocalTime():MM-dd HH:mm}"))
                throw new InvalidOperationException("Idle window should show the frozen duration and reset time");
            if (labels.Any(t => t.Text == "Auto")) throw new InvalidOperationException("Unexpected Auto badge");
        }
        readings[0].UpdatePools([new("codex/primary/5h", "5h", 50, now + 3600, 300)], now);
        readings[1].UpdatePools([new("weekly", "Weekly", 70, now + 5 * 86400, 10080)], now);
        foreach (var reading in readings)
            reading.TokenWindows[reading.Pools[0].Id] = new(500, null, null);
        Reading? opened = null;
        UsagePeriod selectedPeriod = default;
        overlay.UsageRequested += (reading, period) => (opened, selectedPeriod) = (reading, period);
        foreach (var refreshing in new Reading?[] { null, readings[0], readings[1], null })
        {
            foreach (var reading in readings) reading.Refreshing = reading == refreshing;
            overlay.RenderData(readings, new Settings());
            overlay.Tick();
            foreach (var reading in readings)
            {
                var title = overlay.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Text == reading.Provider.DisplayName);
                var header = (DockPanel)title.Parent!;
                var indicator = header.Children.OfType<TextBlock>().Single(t => t != title);
                overlay.Pulse(400);
                if (indicator.Background != null || reading.Refreshing != (indicator.Opacity < 1) ||
                    indicator.Text?.Split(':').Length != 3 || (reading == readings[1] && !indicator.Text.Contains('d')))
                    throw new InvalidOperationException("Wrong provider refresh or countdown");
                header.Measure(Size.Infinity);
                if (header.DesiredSize.Width > 184)
                    throw new InvalidOperationException($"Header too wide: {title.Text} {header.DesiredSize.Width}");
                var panel = (StackPanel)header.Parent!;
                var open = panel.GetLogicalDescendants().OfType<Button>().Single(b => b.Content is DockPanel);
                if (ToolTip.GetTip(open) != null)
                    throw new InvalidOperationException("Unexpected local token tooltip");
                open.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                if (opened != reading || selectedPeriod != (reading == readings[0] ? UsagePeriod.FiveHours : UsagePeriod.Week))
                    throw new InvalidOperationException("Incorrect usage window or period");
            }
        }
        var sample = new Reading(new CodexProvider());
        var pool = new Pool("test", "Test", 90, null, 300);
        sample.UpdatePools([pool], now - 20);
        overlay.RenderData([sample], new Settings());
        if (overlay.GetLogicalDescendants().OfType<TextBlock>().Count(t => t.Text == "—") != 2)
            throw new InvalidOperationException("Missing reset should hide both times");
        pool = pool with { Reset = now + 3600 };
        sample.UpdatePools([pool], now);
        const long currentTokens = 6_781_234;
        sample.TokenWindows[pool.Id] = new(currentTokens, 100, now - 14400);
        overlay.RenderData([sample], new Settings());
        var active = overlay.GetLogicalDescendants().OfType<TextBlock>();
        if (!active.Any(t => t.Text == "Local tokens") || !active.Any(t => t.Text == "6.78M"))
            throw new InvalidOperationException("Missing local token count");
        if (!active.Any(t => t.Text == $"{DateTimeOffset.FromUnixTimeSeconds(now + 3600).ToLocalTime():MM-dd HH:mm}") ||
            active.Any(t => t.Text == "—"))
            throw new InvalidOperationException("Active window should show both times");
        overlay.RenderData(readings, new Settings());
        overlay.Opacity = 0;
        overlay.ShowActivated = false;
        overlay.MaxHeight = 500;
        for (var i = 0; i < 2; i++)
        {
            overlay.Measure(new Size(double.PositiveInfinity, overlay.MaxHeight));
            overlay.Show();
            if (!overlay.IsVisible || overlay.Bounds.Width < 184 || overlay.Bounds.Height <= 0)
                throw new InvalidOperationException("Quota panel did not open");
            foreach (var title in overlay.GetLogicalDescendants().OfType<TextBlock>().Where(t => t.Text is "Codex" or "Antigravity"))
            {
                var header = (DockPanel)title.Parent!;
                var indicator = header.Children.OfType<TextBlock>().Single(t => t != title);
                var width = indicator.Bounds.Width;
                indicator.Measure(Size.Infinity);
                if (indicator.DesiredSize.Width - indicator.Margin.Left > width + 1)
                    throw new InvalidOperationException($"Clipped countdown for {title.Text}: {width} available");
            }
            var hwnd = overlay.TryGetPlatformHandle()!.Handle;
            foreach (byte alpha in new byte[] { 153, 0, 255, 153 })
                if (!WindowsPlatform.SetOverlayAlpha(hwnd, alpha) || !WindowsPlatform.CheckOverlayAlpha(hwnd, alpha))
                    throw new InvalidOperationException("Could not set window alpha");
            overlay.Hide();
            if (overlay.IsVisible) throw new InvalidOperationException("Quota panel did not hide");
        }
        var agyPrefs = new Settings { Warmups = { ["codex"] = new(false, "codex-only") } };
        readings[1].UpdatePools([new("gemini", "Gemini", 100, now + 3600)], now);
        WarmupOptions? agyRequest = null;
        var agyDialog = new WarmupWindow(agyPrefs, readings[1], _ => true, o => agyRequest = o);
        agyDialog.SetModels(AntigravityProvider.ParseModels("gemini-helium-high\tHigh\ngemini-helium-low\tLow\n"));
        var agyControls = agyDialog.GetLogicalDescendants().ToArray();
        var choices = agyControls.OfType<ComboBox>().ToArray();
        choices[0].SelectedIndex = 1;
        choices[1].SelectedItem = "high";
        agyControls.OfType<ToggleSwitch>().Single().IsChecked = true;
        if (agyDialog.Title != "Antigravity Warm-Up" || agyRequest != null || agyPrefs.Warmups["agy"] != new WarmupPreferences(true, "gemini-helium", "high") ||
            agyPrefs.Warmups["codex"] != new WarmupPreferences(false, "codex-only"))
            throw new InvalidOperationException("Antigravity warm-up preferences are not independent");
        var agySend = agyControls.OfType<Button>().Single(b => Equals(b.Content, "Warm Up Now"));
        readings[1].Refreshing = true;
        agyDialog.UpdateState();
        if (!agySend.IsEnabled || choices.Any(c => !c.IsEnabled) || !agyControls.OfType<ToggleSwitch>().Single().IsEnabled)
            throw new InvalidOperationException("Quota refresh disrupted AGY warm-up");
        agySend.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if (agyRequest == null || AntigravityProvider.ModelId(agyRequest) != "gemini-helium-high")
            throw new InvalidOperationException("Wrong AGY model");
        readings[1].Refreshing = false;
        readings[1].UpdatePools([new("gemini", "Gemini", 0, now + 3600)], now);
        agyDialog.UpdateState();
        if (agySend.IsEnabled) throw new InvalidOperationException("Exhausted AGY quota allowed warm-up");
        agyDialog.Close();
        var prefs = new Settings();
        WarmupOptions? submitted = null;
        int sends = 0, saves = 0;
        var dialog = new WarmupWindow(prefs, readings[0], _ => ++saves > 1,
            options => { submitted = options; sends++; });
        dialog.SetModels([new("first", ["low", "medium"]), new("last", ["low"])]);
        var controls = dialog.GetLogicalDescendants().ToArray();
        var selectors = controls.OfType<ComboBox>().ToArray();
        void Click(string label)
        {
            var button = controls.OfType<Button>().Single(b => Equals(b.Content, label));
            if (!button.IsEnabled) throw new InvalidOperationException(label);
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        }
        if (selectors[1].IsEnabled || !Equals(selectors[1].SelectedItem, "low"))
            throw new InvalidOperationException("Automatic effort should be selected and locked");
        if (selectors.Length != 2) throw new InvalidOperationException("Expected one pair of selectors");
        if (saves != 0 || controls.OfType<Button>().Any(b => Equals(b.Content, "Save")))
            throw new InvalidOperationException("Unexpected save during setup");
        selectors[0].SelectedIndex = 1;
        if (saves != 1 || prefs.Warmups["codex"].Model != null || selectors[0].SelectedIndex != 0)
            throw new InvalidOperationException("Failed save did not restore selection");
        selectors[0].SelectedIndex = 1;
        selectors[1].SelectedItem = "medium";
        controls.OfType<ToggleSwitch>().Single().IsChecked = true;
        if (prefs.Warmups["codex"] != new WarmupPreferences(true, "first", "medium") ||
            sends != 0 || saves != 4)
            throw new InvalidOperationException("Auto-save did not persist changes independently");
        readings[0].Refreshing = true;
        dialog.UpdateState();
        if (selectors.Any(s => !s.IsEnabled) || !controls.OfType<ToggleSwitch>().Single().IsEnabled ||
            controls.OfType<TextBlock>().Any(t => t.Text == "Checking quota…"))
            throw new InvalidOperationException("Quota refresh disrupted warm-up settings");
        Click("Warm Up Now");
        if (submitted != new WarmupOptions("first", "medium") || saves != 4 || sends != 1)
            throw new InvalidOperationException("Unexpected manual warm-up");
        readings[0].Refreshing = false;
        var send = controls.OfType<Button>().Single(b => Equals(b.Content, "Warm Up Now"));
        bool locked = false;
        bool countdownValid = true;
        readings[0].WarmupChanged += () =>
        {
            dialog.UpdateState();
            overlay.RenderData([readings[0]], prefs);
            overlay.Pulse(0);
            var button = overlay.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Content, "Warm Up"));
            var foreground = Countdown().Foreground;
            var background = button.Background;
            var ink = button.Foreground;
            var idleColor = readings[0].NeedsWarmup(prefs) ? "#FFAD32" : "#087865";
            countdownValid &= (background as ISolidColorBrush)?.Color ==
                Color.Parse(readings[0].Warming ? "#4285E4" : idleColor);
            overlay.Pulse(400);
            countdownValid &= (button.Background as ISolidColorBrush)?.Color ==
                Color.Parse(readings[0].Warming ? "#2863B8" : idleColor) &&
                button.Foreground == ink &&
                Countdown().Text == "05:00:00" && Countdown().Background == null &&
                Countdown().Opacity == 1 && Countdown().Foreground == foreground;
            if (readings[0].Warming)
                locked = !send.IsEnabled && selectors.All(s => s.IsEnabled) &&
                    controls.OfType<ToggleSwitch>().Single().IsEnabled &&
                    controls.OfType<TextBlock>().Count(t => t.Text?.Contains(readings[0].WarmupHistory[0].Result) == true &&
                        t.Text.Contains('\n')) == 1;
        };
        readings[0].UpdatePools([new("codex/primary/5h", "5h", 100, now + 18010, 300)], now + 10);
        readings[0].UpdatePools([new("codex/primary/5h", "5h", 100, now + 18020, 300)], now + 20);
        overlay.RenderData([readings[0]], prefs);
        foreach (var options in new WarmupOptions?[] { null, submitted })
        {
            locked = false;
            using var cancel = new CancellationTokenSource();
            readings[0].WarmupChanged += cancel.Cancel;
            readings[0].SendWarmup(new TestProvider(), prefs, (_, _) => { cancel.Cancel(); return true; },
                cancel.Token, options).GetAwaiter().GetResult();
            readings[0].WarmupChanged -= cancel.Cancel;
            if (!countdownValid) throw new InvalidOperationException("Incorrect warm-up countdown");
            if (!locked || !send.IsEnabled || selectors.Any(s => !s.IsEnabled))
                throw new InvalidOperationException("Warm-up controls did not lock and recover");
        }
        overlay.Close();
        readings[0].UpdatePools([new("codex/primary/5h", "5h", 0, now + 60, 300)], now);
        dialog.UpdateState();
        if (send.IsEnabled || selectors.Any(s => !s.IsEnabled) || !controls.OfType<ToggleSwitch>().Single().IsEnabled)
            throw new InvalidOperationException("Empty quota should only block sending");
        readings[0].UseAccount(prefs, "overlay", [new(DateTimeOffset.Now, submitted, "Completed"), new(DateTimeOffset.Now.AddMinutes(-1), null, "Failed", true)]);
        dialog.UpdateState();
        if (!controls.OfType<TextBlock>().Any(t => t.Text?.StartsWith("Manual · ") == true &&
            t.Text.Contains("first · medium\nCompleted\n\nAutomatic · ") && t.Text.EndsWith("Failed")))
            throw new InvalidOperationException("Missing recent warm-up activity");
        dialog.Close();
        Console.WriteLine("Overlay checks passed");
    }

    sealed class TestProvider : IQuotaProvider, IWarmupProvider
    {
        public string Name => "Test";
        public WarmupProfile Profile { get; } = new CodexProvider().Profile;
        public int Calls;
        public int Reservations;
        public bool MissingModel;
        public bool MissingCli;
        public WarmupReply? Reply;
        public TaskCompletionSource? Gate;
        public Task<Pool[]> ReadAsync(CancellationToken token)
        {
            if (MissingCli) throw new CliNotFoundException("test");
            throw new NotSupportedException();
        }
        public WarmupReservation? Reserve(Settings settings, Pool[] pools, long observedAt, bool automatic)
        {
            if (!automatic) return CodexProvider.ReserveManual(settings, pools);
            Reservations++;
            if (!Profile.Read(settings).Enabled) return null;
            var previous = settings.WarmupUntil;
            settings.WarmupUntil = observedAt + 18000;
            return new(() => settings.WarmupUntil = previous);
        }
        public Task<WarmupOptions> AutomaticOptions(string? model, string? effort, CancellationToken token) =>
            MissingModel ? Task.FromException<WarmupOptions>(new WarmupSelectionUnavailableException()) :
                Task.FromResult(new WarmupOptions(model!, effort!));
        public async Task<WarmupReply> WarmupAsync(CancellationToken token, WarmupOptions options)
        {
            if (MissingCli) throw new FileNotFoundException();
            Calls++;
            if (Reply is { } reply) return reply;
            if (Gate != null) { await Gate.Task; return WarmupReply.Exchange("Different reply"); }
            return Calls == 1 && options == new WarmupOptions("test-model", "medium") ||
            Calls == 3 && options == new WarmupOptions("automatic-model", "low")
                ? WarmupReply.Exchange("OK") : throw new IOException();
        }
    }

    public static async Task Run(bool live)
    {
        static void Check(bool ok, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ok))] string? condition = null)
        {
            if (!ok) throw new InvalidOperationException($"Check failed: {condition}");
        }
        static bool Rejected(Pool[] pools)
        {
            try { Cli.Validate(pools); }
            catch (InvalidDataException) { return true; }
            return false;
        }
        CheckAppUpdate(Check);
        await CheckResetFeed(Check);
        var providerProbe = new TestProvider { MissingCli = true };
        var detection = new Reading(providerProbe);
        await detection.Refresh(new Settings(), default, () => { });
        Check(!detection.CliDetected);
        providerProbe.MissingCli = false;
        await detection.Refresh(new Settings(), default, () => { });
        Check(detection.CliDetected && detection.QuotaStatus.Contains("Query failed"));
        var folder = Directory.CreateTempSubdirectory("AIQuota-check-");
        var sessions = folder.CreateSubdirectory("sessions");
        var sessionFile = Path.Combine(sessions.FullName, "test.jsonl");
        var path = Path.Combine(folder.FullName, "test.log");
        try
        {
            static string Usage(int time, int total) =>
                "{\"type\":\"event_msg\",\"timestamp\":\"" + DateTimeOffset.FromUnixTimeSeconds(time).ToString("O") +
                "\",\"payload\":{\"type\":\"token_count\",\"info\":{\"total_token_usage\":{\"total_tokens\":" + total + "}}}}\n";
            var counter = new CodexTokens(folder.FullName);
            Pool shortPool = new("codex/primary/5h", "5h", 50, 38000, 300);
            Pool week = new("codex/secondary/7d", "7d", 90, 604800, 10080);
            Check(Overlay.NextReset(new CodexProvider().CountdownPools([shortPool, week])) == shortPool.Reset);
            Check(Overlay.NextReset(new CodexProvider().CountdownPools([shortPool, week with { Reset = 32000 }])) == 32000);
            Check(Overlay.NextReset(new CodexProvider().CountdownPools([shortPool, week with { Remaining = 0 }])) == week.Reset);
            Check(Overlay.NextReset(new CodexProvider().CountdownPools([shortPool, week with { Remaining = 0, Reset = null }])) == null);
            Check(Overlay.NextReset(new CodexProvider().CountdownPools([shortPool with { FrozenSeconds = 18000 }, week])) == week.Reset);
            Check(Overlay.NextReset([]) == null);
            ResetNotice global = new(DateTimeOffset.FromUnixTimeSeconds(30000), false);
            Check(Overlay.NextReset(new CodexProvider().CountdownPools([shortPool, week]), [global], 20000) == 30000);
            Check(Overlay.NextReset(new CodexProvider().CountdownPools([shortPool, week]), [global], 30000) == shortPool.Reset);
            Check(Overlay.NextReset(new CodexProvider().CountdownPools([shortPool, week]), [global with { IsEstimated = true }], 20000) == shortPool.Reset);
            Check(Overlay.NextReset(new CodexProvider().CountdownPools([shortPool, week with { Reset = 25000 }]), [global], 20000) == 25000);
            Check(Overlay.NextReset(new CodexProvider().CountdownPools([shortPool, week with { Remaining = 0 }]), [global], 20000) == 30000);
            Check(Overlay.NextReset([], [global], 20000) == 30000);
            Dictionary<string, long?> prior = new() { [shortPool.Id] = 20000 };
            File.WriteAllText(sessionFile, Usage(19999, 100) + new string('x', 130000) + "\n" +
                Usage(20000, 125) + Usage(20001, 125) + Usage(20002, 150).TrimEnd());
            var totals = counter.Read([shortPool, week], prior, 20010, default);
            Check(totals[shortPool.Id] == new TokenWindow(25, 100, 20000));
            Check(totals[week.Id].Current == 125);
            File.AppendAllText(sessionFile, "\n" + Usage(20003, 155));
            Check(counter.Read([shortPool], prior, 20010, default)[shortPool.Id].Current == 55);
            Check(new CodexTokens(folder.FullName).Read([shortPool], prior, 20010, default)[shortPool.Id].Current == 55);
            Check(counter.Read([shortPool with { FrozenSeconds = 18000 }], prior, 20010, default)[shortPool.Id].Current == null);
            Check(Overlay.Compact(12000000) == "12M");
            Check(Overlay.Compact(1_250_000_000) == "1.25B");
            using var watcher = new SessionWatcher();
            watcher.Start(folder.FullName);
            Check(watcher.Active);
            var limits = """
                "rate_limits":{"limit_id":"codex","primary":{"window_minutes":300,"resets_at":38000,"used_percent":55},"secondary":{"window_minutes":10080,"resets_at":604800,"used_percent":13}},
                """;
            File.AppendAllText(sessionFile, Usage(20020, 170).Replace("\"info\"", limits + "\"info\""));
            string[] changes = [];
            for (var attempt = 0; attempt < 100 && changes.Length == 0; attempt++)
            {
                await Task.Delay(25);
                changes = watcher.Drain();
            }
            Check(changes.Contains(sessionFile, StringComparer.OrdinalIgnoreCase));
            Check(counter.Read([shortPool, week], prior, 20021, default, changes)[shortPool.Id].Current == 70);
            var stats = counter.History(default);
            Check(stats.Rows(UsagePeriod.FiveHours) is [{ Tokens.Total: 70, Used: 55 }]);
            Check(stats.Rows(UsagePeriod.Week) is [{ Tokens.Total: 170, Used: 13 }]);
            Check(stats.Rows(UsagePeriod.Day).Sum(r => r.Tokens.Total) == 170);
            Check(stats.Rows(UsagePeriod.Month).Sum(r => r.Tokens.Total) == 170);
            var split = new UsageHistory([new(20020, 1, 100, new(100, 80, 10, 20, 5)),
                new(25000, 2, 150, new(50, 30, 5, 20, 2))],
                [counter.Latest!, new(DateTimeOffset.FromUnixTimeSeconds(25001), new(300, 43000, 99), null)]);
            Check(split.Rows(UsagePeriod.FiveHours) is [{ Tokens.Total: 50 }, { Early: true, Tokens.Total: 100 }]);
            var weeklySplit = new UsageHistory([new(20020, 1, 100, new(100, 80, 10, 20, 5)),
                new(25000, 2, 150, new(50, 30, 5, 20, 2))],
                [counter.Latest!, new(DateTimeOffset.FromUnixTimeSeconds(25001), null, new(10080, 629800, 99))],
                [new(10080, 25000, 629800, 26000, 1, null, false)]);
            Check(weeklySplit.Rows(UsagePeriod.Week) is
                [{ Tracked: true, Tokens.Total: 50 }, { Tracked: false, Early: true, Tokens.Total: 100 }]);
            Check(split.Rows(UsagePeriod.Month).Single().Tokens == new TokenCounts(150, 110, 15, 40, 7));
            var rounded = new UsageHistory([], [counter.Latest!,
                new(DateTimeOffset.FromUnixTimeSeconds(20025), new(300, 38001, 40), null)]);
            Check(rounded.Rows(UsagePeriod.FiveHours) is [{ Used: 60, Early: false }]);
            var boundary = new DateTimeOffset(new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Local)).ToUnixTimeSeconds();
            using (var batch = new UsageStore(":memory:"))
            {
                var first = new LocalSnapshot(DateTimeOffset.FromUnixTimeSeconds(boundary), new(300, 38000, 42), null);
                var second = new LocalSnapshot(first.Time.AddSeconds(1), null, new(10080, 604800, 85));
                batch.Save(new FileInfo(sessionFile), 0, default, [], [first, second]);
                Check(batch.Latest(boundary) == first && batch.Latest(boundary + 1) == second);
            }
            var calendar = new UsageHistory([
                new(boundary - 1, 1, 1, new(1, 1, 0, 0, 0)),
                new(boundary, 2, 3, new(2, 1, 0, 1, 0)),
                new(boundary + 1, 3, 6, new(3, 2, 1, 1, 0))
            ], []);
            foreach (var period in new[] { UsagePeriod.Day, UsagePeriod.Month })
                Check(calendar.Rows(period) is [{ Tokens.Total: 5 }, { Tokens.Total: 1 }]);
            var monitor = new Reading(new CodexProvider());
            monitor.UseAccount(new(), "local");
            monitor.UpdatePools([shortPool, week], 20010);
            Check(monitor.Due == 20070);
            Check(monitor.ApplySnapshot(counter.Latest!, 20021));
            Check(monitor.DisplayPools[0].Remaining == 45 && monitor.DisplayPools[1].Remaining == 87);
            Check(monitor.Pools[0].Remaining == 50 && monitor.Pools[1].Remaining == 90);
            monitor.UpdatePools([shortPool, week], 20025);
            Check(!monitor.ApplySnapshot(counter.Latest!, 20026) && monitor.DisplayPools[0].Remaining == 50);
            monitor.ApplySnapshot(new(DateTimeOffset.FromUnixTimeSeconds(20040), new(300, 38040, 100), null), 20041);
            Check(monitor.Due == 20041 && monitor.DisplayPools[0].Remaining == 50);
            monitor.UpdatePools([shortPool with { Reset = 20060 }, week], 20050);
            Check(monitor.Due == 20060);
            var reopened = new CodexTokens(folder.FullName);
            Check(reopened.History(default).Rows(UsagePeriod.Day).Sum(r => r.Tokens.Total) == 170 && reopened.FilesRead == 0);
            File.AppendAllText(sessionFile, Usage(20030, 190));
            Check(reopened.History(default).Rows(UsagePeriod.Day).Sum(r => r.Tokens.Total) == 190 && reopened.FilesRead == 1);
            var moved = Path.Combine(sessions.FullName, "moved.jsonl");
            File.Move(sessionFile, moved);
            try { Check(reopened.History(default).Rows(UsagePeriod.Day).Sum(r => r.Tokens.Total) == 190); }
            finally { File.Delete(moved); }
            Check(new CodexTokens(folder.FullName).History(default).Rows(UsagePeriod.Day).Sum(r => r.Tokens.Total) == 190);
            var cachePath = Path.Combine(folder.FullName, UsageStore.FileName);
            using (var store = new UsageStore(cachePath))
            {
                store.Observe("A", [shortPool, week], 20021);
                store.Observe("B", [shortPool with { Remaining = 20 }], 20022);
                store.Observe("A", [shortPool with { Remaining = 60 }], 20025);
                Check(store.Last("A", shortPool.Id, true) == null);
                Check(store.Last("B", shortPool.Id, false)?.Used == 80);
                store.Observe("A", [shortPool with { Reset = 38030, Remaining = 99 }], 20031);
                Check(store.Last("A", shortPool.Id, true) is { Early: true, Closed: 20030, Used: 40 });
                Check(store.Last("A", week.Id, false) is { Closed: null });
                Check(store.Last("B", shortPool.Id, true) == null);
            }
            using (var store = new UsageStore(cachePath))
            {
                Check(store.History("A").Rows(UsagePeriod.FiveHours) is
                    [{ Tracked: true, Closed: false, Tokens.Total: 20 }, { Tracked: true, Early: true, Tokens.Total: 70 }]);
                var idle = shortPool with { Reset = 56030, Remaining = 100, FrozenSeconds = 18000 };
                store.Observe("A", [idle], 38030);
                store.Observe("A", [idle with { Reset = 56040 }], 38040);
                Check(store.Last("A", shortPool.Id, false) == null);
                Check(store.Last("A", shortPool.Id, true) is { Closed: 38030, Early: false });
                Check(store.History("A").Rows(UsagePeriod.FiveHours).Length == 2);
            }
            Log.Append(path, "first", 1);
            Log.Append(path, "second", 1);
            Log.Append(path, "third", 1);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Log.Append(path, "locked", 1024);
            Check(File.ReadAllLines(path).SequenceEqual(["third"]));
            Check(!File.Exists(path + ".1"));
            Log.FileName = path;
            Log.Warmup("window opened");
            Log.Error("test", new Exception("private-value"));
            Log.Info("line one\nline two");
            using var codexScope = new Log.Scope(Log.Category.Codex);
            using var response = CodexLog.Response(42, """
                {"id":1,"result":{"rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":12}}},"accessToken":"private-value","email":"private-value"}}
                """);
            Check(response.RootElement.GetProperty("result").GetProperty("accessToken").GetString() == "private-value");
            using var error = CodexLog.Response(42, """{"id":2,"error":{"code":401,"message":"Unauthorized private-value"}}""");
            using var output = new StreamReader(new MemoryStream("OK\nprivate-value"u8.ToArray()));
            var captured = new System.Text.StringBuilder();
            using (new Log.Scope(Log.Category.Warmup))
                await Task.Run(() => CodexLog.ReadOutput(output, 42, false, default, captured));
            Check(captured.ToString().Trim().ReplaceLineEndings("\n") == "OK\nprivate-value");
            Check(!WarmupLog.Exchange(captured.ToString(), true).Contains("private-value"));
            Check(WarmupLog.Exchange("").EndsWith("(no output)"));
            Log.Info("refresh");
            var logged = new WarmupRun(DateTimeOffset.UtcNow, new("first", "low"), "Unconfirmed", true);
            Log.Stop();
            var entries = File.ReadAllLines(path);
            Check(entries.All(e => !e.Contains("private-value")));
            Check(entries.Any(e => e.Contains("[Codex] INFO refresh")));
            Check(entries.Any(e => e.Contains("<< stdout OK")));
            Check(entries.Any(e => e.Contains("unauthorized")));
            Check(entries.Any(e => e.Contains("line one line two")));
            Check(entries.Any(e => e.Contains("[System] ERROR test Exception")));
            var prefix = $"{logged.Time.AddMinutes(-1):O} [1:1] [Warmup] INFO ";
            Log.Append(path, prefix + "Manual warm-up model=first effort=medium result=Unconfirmed");
            Log.Append(path, prefix + "Manual warm-up model=first effort=medium result=Completed");
            Log.Append(path, prefix + $"Automatic warm-up account=A started={logged.Time:O} model=first effort=low result=Unconfirmed");
            Log.Append(path, prefix + "Codex command: codex exec --model first --effort low \"Reply only OK. Do not use tools.\"");
            Log.Append(path, prefix + "Codex pid=42 << stdout OK");
            Log.Append(path, prefix + $"Automatic warm-up account=A started={logged.Time:O} model=first effort=low result=Sent · Awaiting quota check");
            Log.Append(path, prefix + $"Automatic warm-up account=A started={logged.Time:O} model=first effort=low result=Sent · Quota window active");
            Log.Append(path, prefix + "Manual warm-up account=A started=bad model= effort= result=Cancelled");
            var legacyPath = Path.Combine(folder.FullName, "settings.json");
            var upgradePath = Path.Combine(folder.FullName, "upgrade.db");
            var flat = new LegacyWarmups(true, "first", "low", false, "gemini", "high", [logged]);
            File.WriteAllBytes(legacyPath, JsonSerializer.SerializeToUtf8Bytes(flat, QuotaJson.Default.LegacyWarmups));
            var upgraded = State.Load(upgradePath, legacyPath, path);
            Check(upgraded.Warmups["codex"] == new WarmupPreferences(true, "first", "low"));
            Check(upgraded.Warmups["agy"] == new WarmupPreferences(false, "gemini", "high"));
            using (var store = new UsageStore(upgradePath))
                Check(store.Warmups(AntigravityProvider.HistoryKey).Single() == logged);
            State.Save(upgradePath, upgraded, "A", logged with { Result = "Codex" });
            State.Save(upgradePath, upgraded, AntigravityProvider.HistoryKey, logged with { Result = "AGY" });
            State.Load(upgradePath, legacyPath, path);
            using (var store = new UsageStore(upgradePath))
            {
                Check(store.Warmups("A") is [{ Result: "Codex" }]);
                Check(store.Warmups(AntigravityProvider.HistoryKey) is [{ Result: "AGY" }]);
                Check(!System.Text.Encoding.UTF8.GetString(store.LoadSettingsData()!).Contains("AgyHistory"));
            }
            File.Delete(legacyPath + ".bak");
            var prefs = new Settings { Theme = "Dark", WarmupAccount = "A", WarmupUntil = 500, Language = Localization.Chinese };
            File.WriteAllBytes(legacyPath, JsonSerializer.SerializeToUtf8Bytes(prefs, QuotaJson.Default.Settings));
            var migrated = State.Load(cachePath, legacyPath, path);
            Check(!File.Exists(legacyPath) && File.Exists(legacyPath + ".bak"));
            Check(migrated.Theme == "Dark" && migrated.WarmupUntil == 500);
            using (var store = new UsageStore(cachePath))
                Check(store.Warmups("A") is [{ Automatic: true, Result: "Prompt: Reply only OK. Do not use tools. · Reply: OK" }, { Automatic: false, Result: "Completed" }]);
            migrated.Theme = "Light";
            State.Save(cachePath, migrated, "A", logged);
            State.Save(cachePath, migrated, "A", logged with { Result = "Cancelled" });
            var oldDatabase = Path.Combine(folder.FullName, "usage.db");
            File.Move(cachePath, oldDatabase);
            Check(UsageStore.ResolvePath(folder.FullName) == cachePath && !File.Exists(oldDatabase));
            File.WriteAllText(oldDatabase, "untouched");
            Check(UsageStore.ResolvePath(folder.FullName) == cachePath && File.ReadAllText(oldDatabase) == "untouched");
            File.WriteAllText(legacyPath, "invalid");
            Check(State.Load(cachePath, legacyPath, path).Theme == "Light");
            try { reopened.History(default, "A", rebuild: true); Check(false); }
            catch (InvalidDataException) { }
            Check(reopened.History(default, "A", false).Rows(UsagePeriod.Day).Sum(r => r.Tokens.Total) == 190);
            File.WriteAllText(sessionFile, Usage(20050, 33));
            var rebuilt = reopened.History(default, "A", rebuild: true);
            Check(rebuilt.Rows(UsagePeriod.Day).Sum(r => r.Tokens.Total) == 33);
            Check(rebuilt.Rows(UsagePeriod.FiveHours).Length == 2);
            using (var store = new UsageStore(cachePath))
            {
                Check(store.Warmups("A") is [{ Result: "Cancelled" }, { Result: "Completed" }]);
                Check(store.Warmups("B").Length == 0);
                Check(!System.Text.Encoding.UTF8.GetString(store.LoadSettingsData()!).Contains("AgyHistory"));
            }
            using (var file = File.OpenWrite(path)) file.SetLength(Log.Limit - 4);
            Log.Append(path, "测");
            Check(!File.Exists(path + ".1"));
            Check(File.ReadAllLines(path).SequenceEqual(["测"]));
        }
        finally
        {
            File.Delete(path);
            File.Delete(sessionFile);
            File.Delete(Path.Combine(folder.FullName, "upgrade.db"));
            File.Delete(Path.Combine(folder.FullName, "usage.db"));
            File.Delete(Path.Combine(folder.FullName, UsageStore.FileName));
            File.Delete(Path.Combine(folder.FullName, "settings.json"));
            File.Delete(Path.Combine(folder.FullName, "settings.json.bak"));
            sessions.Delete();
            folder.Delete();
        }
        var s = new Settings();
        Pool[] Pair(long end, decimal remaining) =>
            [new("a", "A", remaining, end), new("b", "B", remaining, end)];
        Check(State.Observe(s, "test", Pair(100, 100), 1).Count == 0);
        Check(State.Observe(s, "test", Pair(100, 20), 99).Count == 0);
        Check(State.Observe(s, "test", Pair(100, 20), 101).Count == 0);
        Check(State.Observe(s, "test", Pair(200, 100), 102).Count == 2);
        var json = JsonSerializer.Serialize(s, QuotaJson.Default.Settings);
        s = JsonSerializer.Deserialize(json, QuotaJson.Default.Settings)!;
        Check(State.Observe(s, "test", Pair(200, 100), 105).Count == 0);
        Check(State.Observe(s, "test", Pair(100, 20), 106).Count == 0);
        Check(State.Observe(s, "test", Pair(200, 100), 107).Count == 0);
        Check(Pair(1, 99.99m)[0].Percent != "100%");
        Check(!Rejected(Pair(1, 100)) && !Rejected(Pair(1, 0)));
        Check(Rejected([]) && Rejected(Pair(1, -1)) && Rejected(Pair(1, 101)));
        var duplicate = Pair(1, 50)[0];
        Check(Rejected([duplicate, duplicate]));
        using var missingReset = JsonDocument.Parse("""{"rateLimits":{"extra":{"remainingPercent":42,"limit":100}}}""");
        Check(CodexProvider.Parse(missingReset.RootElement).Single() is { Remaining: 42, Reset: null });
        var codex = CodexProvider.Parse(JsonElement.Parse("""
            {"rateLimitsByLimitId":{"x":{"primary":{"usedPercent":22},"other":{"usedPercent":13,"windowDurationMins":45}},"y":{"primary":{"usedPercent":72}}}}
            """));
        Check(codex.Length == 3 && codex[2].Remaining == 28 && codex[0].Reset == null);
        var area = new PixelRect(-1920, 40, 1920, 1040);
        PixelRect Drag(int x, int y, double scale = 1) =>
            App.SnapMoving(new(x, y, 212, 300), area, scale);
        Check(Drag(-1910, 52) == new PixelRect(-1920, 40, 212, 300));
        Check(Drag(-224, 788) == new PixelRect(-212, 780, 212, 300));
        Check(Drag(-225, 767) == new PixelRect(-225, 767, 212, 300));
        Check(Drag(-225, 767, 1.5) == new PixelRect(-212, 780, 212, 300));
        var hover = new App.HoverState();
        var origin = new PixelPoint(0, 0);
        var right = new PixelPoint(1, 0);
        var down = new PixelPoint(1, 1);
        Check(hover.Sample(null, 0) == 153);
        Check(hover.Sample(origin, 10) == 0 && hover.Sample(origin, 809) == 0);
        Check(hover.Sample(right, 810) == 0 && hover.Sample(right, 1609) == 0);
        Check(hover.Sample(right, 1610) == 255 && hover.Sample(down, 1620) == 255);
        Check(hover.Sample(origin, 1630) == 255 && hover.Sample(null, 1640) == 153);
        Check(hover.Sample(origin, 1650) == 0 && hover.Sample(origin, 2449) == 0);
        Check(hover.Sample(origin, 2450) == 255);
        Check(hover.Sample(null, 5000, warmup: true) == 255);
        Check(hover.Sample(origin, 5001, warmup: true) == 255);
        Check(hover.Sample(origin, 6001) == 0 && hover.Sample(null, 6002) == 153);
        var provider = new CodexProvider();
        var full = CodexProvider.Parse(JsonElement.Parse("""
            {"rateLimits":{"limitId":"codex","primary":{"usedPercent":0,"windowDurationMins":300,"resetsAt":19000},
             "secondary":{"usedPercent":5,"windowDurationMins":10080,"resetsAt":605800}}}
            """));
        Check(full[0].Name == "codex · 5h" && full[1].Name == "codex · 7d");
        var alternate = CodexProvider.Parse(JsonElement.Parse("""
            {"rateLimits":{"primary":{"remainingPercent":100,"limit":500,"windowDurationMins":300,"resetsAt":19000}}}
            """));
        Check(CodexProvider.PendingWarmup(new(), alternate, 1000)?.Until == 19000);
        Check(CodexProvider.Primary([new("codex/primary", "primary", 42, 1500)])?.Reset == 1500);
        var accountA = CodexProvider.Identify(JsonElement.Parse("""{"account":{"email":"a@example.org","workspaceName":"A"}}"""))!;
        var accountB = CodexProvider.Identify(JsonElement.Parse("""{"account":{"email":"a@example.org","workspaceName":"B"}}"""))!;
        Check(accountA != accountB && !accountA.Contains('@') && CodexProvider.Identify(JsonElement.Parse("""{"account":null}""")) == null);
        var scoped = new Settings { WarmupUntil = 19000 };
        scoped.SelectAccount(accountA);
        scoped.SelectAccount(accountB);
        Check(scoped.WarmupUntil == 0);
        scoped.WarmupUntil = 20000;
        scoped = JsonSerializer.Deserialize(JsonSerializer.Serialize(scoped, QuotaJson.Default.Settings), QuotaJson.Default.Settings)!;
        scoped.SelectAccount(accountA);
        Check(scoped.WarmupUntil == 19000);
        scoped.SelectAccount(accountB);
        Check(scoped.WarmupUntil == 20000);
        var timer = new Reading(provider);
        timer.UpdatePools([.. full], 1000);
        Check(timer.Pools[0].FrozenSeconds == 18000 && timer.Due == 1010);
        Check(Overlay.NextReset([timer.Pools[0]]) == null);
        Check(timer.Pools[1].FrozenSeconds == null);
        var used = new Reading(provider);
        used.UpdatePools([full[0] with { Remaining = 99.99m }, full[1] with { Remaining = 0 }], 1000);
        Check(used.Pools.All(p => p.FrozenSeconds == null) && used.Due == 1060);
        var history = new Settings();
        State.Observe(history, "Codex", timer.Pools, 1000);
        Check(history.Cycles["Codex/" + full[0].Id].Reset == null);
        timer.UpdatePools([full[0] with { Reset = 19009 }, full[1]], 1010);
        Check(timer.Pools[0].FrozenSeconds == 18000 && timer.Pools[1].FrozenSeconds == null);
        Check(Overlay.NextReset([timer.Pools[0]]) == null);
        Check(timer.Due == 1070);
        timer.UpdatePools([full[0] with { Reset = 19310 }, full[1]], 1310);
        Check(timer.Pools[0].FrozenSeconds == 18000);
        timer.UpdatePools([full[0] with { Reset = 19400 }, full[1]], 1610);
        Check(timer.Pools[0].FrozenSeconds == null);
        timer.UpdatePools([full[0] with { Reset = 19400 }, full[1]], 1910);
        Check(timer.Pools[0].FrozenSeconds == null);
        timer.UpdatePools([full[0] with { Reset = 19400 }, full[1]], 19380);
        Check(timer.Due == 19400);
        timer.UpdatePools([full[0] with { Reset = 19400 }, full[1]], 19400);
        Check(timer.Due == 19460);
        timer.UpdatePools([full[0] with { Reset = 37400 }, full[1]], 19400);
        Check(timer.Pools[0].FrozenSeconds == 18000 && timer.Due == 19410);
        s.Theme = "\u6DF1\u8272";
        s.Cycles["Codex/codex/primary/5 \u5C0F\u65F6"] = new(19000, 100, 123);
        State.UpgradeSettings(s);
        Check(s.Theme == "Dark" && s.Cycles["Codex/" + full[0].Id].Notified == 123);
        Check(!provider.ReserveWarmup(s, full, 1000));
        s.Warmups["codex"] = new(true);
        Check(!provider.ReserveWarmup(s, full, 19000));
        Check(!provider.ReserveWarmup(s, full, 19001));
        Check(!provider.ReserveWarmup(s, [full[0] with { Remaining = 99.99m }], 1000));
        Check(!provider.ReserveWarmup(s, [full[0] with { Reset = null }], 1000));
        Check(!provider.ReserveWarmup(s, [full[0] with { WindowMinutes = null }], 1000));
        var weekly = full[1] with { Remaining = 100 };
        var active = full[0] with { Remaining = 42 };
        var independent = new Settings { Warmups = { ["codex"] = new(true) }, WarmupUntil = 19000 };
        independent.SelectAccount("A");
        Check(CodexProvider.PendingWarmup(independent, [active, weekly], 1006)?.WeeklyUntil == 605800);
        Check(!provider.ReserveWarmup(independent, [active with { Remaining = 0 }, weekly], 1000));
        Check(provider.ReserveWarmup(independent, [active, weekly], 1000));
        Check(independent.WarmupUntil == 19000 && independent.WeeklyWarmupUntil == 605800);
        independent.SelectAccount("B");
        Check(provider.ReserveWarmup(independent, [full[0], weekly], 1000));
        Check(!provider.ReserveWarmup(independent, [full[0], weekly], 1000));
        independent.SelectAccount("A");
        Check(!provider.ReserveWarmup(independent, [weekly], 1000));
        Check(provider.ReserveWarmup(independent, [full[0] with { Reset = 37000 }, weekly], 19000));
        Check(!provider.ReserveWarmup(s, [full[0], full[1] with { Remaining = 0 }], 1000));
        var blocked = new Reading(provider);
        blocked.UpdatePools([full[0], full[1] with { Remaining = 0 }], 1000);
        Check(blocked.WarmupBlocked && !blocked.SuggestWarmup(new()));
        var untouched = new Settings();
        await blocked.WarmUpNow(untouched, default, (_, _) => true, new("test", "low"));
        Check(untouched.WarmupUntil == 0 && blocked.WarmupHistory.Length == 0);
        blocked.UpdatePools([full[0] with { Remaining = 0 }, full[1]], 1000);
        Check(blocked.WarmupBlocked && !blocked.SuggestWarmup(new()));
        blocked.UseAccount(untouched, "test");
        var current = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var partial = new Reading(provider);
        partial.UseAccount(new(), "test");
        partial.UpdatePools([full[0] with { Reset = current + 14400 }], current);
        Check(!partial.NeedsWarmup(new()) && partial.Due == current + 10);
        partial.UpdatePools([full[0] with { Reset = current + 14410 }], current + 10);
        Check(partial.SuggestWarmup(new()) && partial.Due == current + 70);
        blocked.UpdatePools([full[0] with { Reset = current + 18000 }, full[1]], current);
        Check(!blocked.NeedsWarmup(new()));
        blocked.UpdatePools([full[0] with { Reset = current + 18000 }, full[1]], current + 10);
        Check(!blocked.NeedsWarmup(new()) && blocked.Pools[0].FrozenSeconds == null);
        blocked.UpdatePools([full[0] with { Reset = current + 18020 }, full[1]], current + 20);
        blocked.UpdatePools([full[0] with { Reset = current + 18030 }, full[1]], current + 30);
        Check(!blocked.WarmupBlocked && blocked.SuggestWarmup(new()) && !blocked.SuggestWarmup(s));
        Check(provider.ReserveWarmup(s, full, 1002));
        s = JsonSerializer.Deserialize(JsonSerializer.Serialize(s, QuotaJson.Default.Settings), QuotaJson.Default.Settings)!;
        Check(!provider.ReserveWarmup(s, [full[0] with { Reset = 19300 }], 1300));
        Check(provider.ReserveWarmup(s, [full[0] with { Reset = 37000 }], 19000));
        var agy = AntigravityProvider.Parse(JsonElement.Parse("""
            {"status":"SUCCESS","command":{"data":{"groups":[{"name":"Gemini Models","buckets":[{"name":"A","id":"x","window":"weekly","remaining_fraction":0.345,"reset_time":"2026-12-30T00:49:29Z"}]}]}}}
            """));
        Check(agy.Single() is { Remaining: 34.5m, Id: "Gemini Models/x", Name: "Gemini · Weekly" });
        Check(agy.Single().WindowMinutes == 10080);
        var generation = AgyTokens.Parse([10, 2, 8, 100, 74, 9, 16, 144, 3, 24, 12, 40, 100, 72, 10]);
        Check(generation is { Time: 100, Delta: { Input: 500, Output: 12, Reasoning: 10, Cached: 100, Total: 512 } });
        Check(AgyTokens.Parse([10, 2, 8, 100, 74, 9, 16]) == null);
        var agyWeek = new UsageHistory([generation!.Value, generation.Value with { Time = 604900 },
            generation.Value with { Time = 1209700 }], [], agyWeeklyEnd: 1209700);
        Check(agyWeek.WeeklyTokens(1209700) == new TokenWindow(512, 512, 604900));
        Check(agyWeek.Rows(UsagePeriod.Week).Length == 2);
        var agyModels = AntigravityProvider.ParseModels("gemini-4-hydrogen-low\tHydrogen\ngemini-helium-high\tHigh\ngemini-helium-low\tLow");
        var preferred = AntigravityProvider.DefaultModel(agyModels);
        Check(AntigravityProvider.ModelId(new(preferred.Id, preferred.PreferredEffort)) == "gemini-helium-low");
        Check(AntigravityProvider.DefaultModel([agyModels[0]]) == agyModels[0]);
        Check(AntigravityProvider.WarmupResult(JsonElement.Parse("""
            {"status":"SUCCESS","response":"OK\n","usage":{"input_tokens":2003,"output_tokens":12,"thinking_tokens":10,"total_tokens":2015}}
            """)) == "Warm-up complete · 2015 tokens · Input · 2003 · Output · 12 · Reasoning · 10");
        Check(AntigravityProvider.WarmupResult(JsonElement.Parse("""{"status":"ERROR","response":"OK"}""")) == "Unconfirmed");
        var agyProvider = new AntigravityProvider();
        var agySettings = new Settings { WarmupUntil = 123, WeeklyWarmupUntil = 456 };
        var agyReading = new Reading(agyProvider) { Refreshing = true };
        agyReading.UpdatePools([new("gemini", "Gemini", 100, null)], DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Check(agyProvider.Profile.Select(agyModels, null, null) == new WarmupOptions("gemini-helium", "low"));
        Check(!agyReading.NeedsWarmup(agySettings));
        agyProvider.Profile.Write(agySettings, new(true));
        var probe = new Reading(agyProvider);
        var quota = agy[0] with { Remaining = 100, Reset = current + 604800 };
        var jitter = new Reading(agyProvider);
        jitter.UpdatePools([quota], current);
        Check(jitter.Due == current + 10);
        jitter.UpdatePools([quota with { Reset = quota.Reset + 16 }], current + 10);
        Check(!jitter.NeedsWarmup(agySettings) && jitter.Due == current + 70);
        jitter.UpdatePools([quota with { Reset = quota.Reset + 90 }], current + 70);
        Check(!jitter.NeedsWarmup(agySettings) && jitter.Due == current + 130);
        jitter.UpdatePools([quota with { Reset = quota.Reset + 150 }], current + 130);
        Check(jitter.NeedsWarmup(agySettings) && jitter.Due == current + 190);
        probe.UpdatePools([quota], current);
        Check(Overlay.NextReset(probe.DisplayPools) == null);
        Check(!probe.NeedsWarmup(agySettings));
        probe.UpdatePools([quota], current + 60);
        Check(!probe.NeedsWarmup(agySettings) && probe.Pools[0].FrozenSeconds == null);
        probe.UpdatePools([quota with { Reset = quota.Reset + 120 }], current + 120);
        probe.UpdatePools([quota with { Reset = quota.Reset + 180 }], current + 180);
        Check(probe.NeedsWarmup(agySettings));
        Check(Overlay.NextReset(probe.DisplayPools) == null);
        var reservation = ((IWarmupProvider)agyProvider).Reserve(agySettings, probe.Pools, current + 180, true);
        Check(reservation != null && !probe.NeedsWarmup(agySettings));
        reservation!.Rollback!();
        Check(probe.NeedsWarmup(agySettings));
        probe.UpdatePools([quota with { Remaining = 99, Reset = quota.Reset + 240 }], current + 240);
        Check(!probe.NeedsWarmup(agySettings));
        using (var stop = new CancellationTokenSource())
        {
            List<WarmupRun> saved = [];
            await agyReading.WarmUpNow(agySettings, stop.Token, (_, run) =>
            {
                saved.Add(run);
                stop.Cancel();
                return true;
            }, new("gemini-helium", "low"));
            Check(saved is [{ Result: "Unconfirmed" }, { Result: "Cancelled" }] && saved[0].Time == saved[1].Time);
            Check(agyReading.CanWarmUp && agyReading.WarmupHistory.Single() == saved[1]);
            Check(agySettings.WarmupUntil == 123 && agySettings.WeeklyWarmupUntil == 456);
        }
        const string summary = "Warm-up complete · 411 tokens · Input · 400";
        var quotaStatus = agyReading.QuotaStatus;
        var simulated = new TestProvider { Reply = new(summary, summary) };
        Check(await agyReading.SendWarmup(simulated, agySettings, (_, _) => true, default, new("gemini-helium", "low")));
        Check(agyReading.QuotaStatus == quotaStatus && agyReading.WarmupHistory[0].Result == summary);
        var fake = new TestProvider();
        var reading = new Reading(fake);
        var manual = new Settings();
        var start = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var models = CodexProvider.ParseModels(JsonElement.Parse("""
            {"data":[{"model":"a-mini","isDefault":true,"supportedReasoningEfforts":[{"reasoningEffort":"medium"}]},
            {"model":"test-model","supportedReasoningEfforts":[{"reasoningEffort":"medium"},{"reasoningEffort":"low"}]},
            {"model":"hidden","hidden":true,"supportedReasoningEfforts":[{"reasoningEffort":"high"}]}]}
            """));
        Check(models[^1].Id == "test-model" && models[^1].PreferredEffort == "low" && models[0].PreferredEffort == "medium");
        Check(provider.Profile.Select(models, null, null) == new WarmupOptions("test-model", "low"));
        Check(provider.Profile.Select(models, null, "medium") == new WarmupOptions("test-model", "medium"));
        Check(provider.Profile.Select(models, "a-mini", "medium") == new WarmupOptions("a-mini", "medium"));
        Check(provider.Profile.Select(models, "missing", null) == null);
        Check(provider.Profile.Select(models, "a-mini", "low") == null);
        manual.Warmups["codex"] = new(false, "automatic-model", "low");
        var choice = new WarmupOptions(models[^1].Id, "medium");
        var stale = new Reading(provider);
        stale.UpdatePools([.. full], start);
        Check(!stale.CanWarmUp);
        stale.UseAccount(scoped, accountB);
        stale.UpdatePools([.. full], start - 100);
        Check(!stale.CanWarmUp);
        var errors = new TestProvider { MissingModel = true };
        var attempts = new Reading(errors);
        var retry = new Settings { Warmups = { ["codex"] = new(true, choice.Model, choice.Effort) } };
        attempts.UpdatePools([full[0] with { Reset = start + 15 }], start - 10);
        attempts.UpdatePools([full[0] with { Reset = start + 25 }], start);
        Check(!await attempts.SendWarmup(errors, retry, (_, _) => true, default));
        Check(errors.Reservations == 0 && retry.WarmupUntil == 0 && errors.Calls == 0);
        errors.MissingModel = false;
        await attempts.WarmUpNow(retry, default, (_, _) => false, choice);
        Check(errors.Calls == 0 && retry.WarmupUntil == 0 && attempts.WarmupHistory[0].Result == "Skipped · Save failed");
        Check(attempts.WarmupSaveFailed && attempts.QuotaStatus == " · Loading");
        errors.MissingCli = true;
        Check(!await attempts.SendWarmup(errors, retry, (_, _) => true, default));
        Check(errors.Reservations == 1 && retry.WarmupUntil == 0 && errors.Calls == 0);
        errors.MissingCli = false;
        await attempts.WarmUpNow(retry, default, (_, _) => true, choice);
        Check(retry.WarmupUntil == start + 25 && errors.Calls == 1);
        attempts.UpdatePools([full[0] with { Reset = start + 25, Remaining = 99 }], start + 10);
        Check(attempts.WarmupHistory[0].Result == WarmupLog.Exchange("OK"));
        Check(!attempts.WarmupSaveFailed && attempts.QuotaStatus == " · Loading");
        errors.Gate = new();
        errors.Gate.SetResult();
        attempts.UpdatePools([full[0] with { Reset = start + 18000 }], start);
        await attempts.WarmUpNow(retry, default, (_, _) => true, choice);
        var sliding = new Reading(provider);
        sliding.UseAccount(retry, "test", attempts.WarmupHistory);
        sliding.UpdatePools([full[0] with { Reset = start + 18000 }], start);
        sliding.UpdatePools([full[0] with { Reset = start + 18010 }], start + 10);
        Check(sliding.WarmupHistory[0].Result == WarmupLog.Exchange("Different reply"));
        Check(retry.WarmupUntil == start + 18000);
        var gated = new TestProvider { Gate = new() };
        var concurrent = new Reading(gated) { Refreshing = true };
        var preferences = new Settings();
        var firstRun = concurrent.WarmUpNow(preferences, default, (_, _) => true, choice);
        Check(concurrent.Warming && !firstRun.IsCompleted && concurrent.QuotaStatus == " · Loading");
        var pendingRun = concurrent.WarmupHistory.Single();
        Check(pendingRun.Result == "Sending…" && pendingRun.Options == choice);
        var duplicateRun = concurrent.WarmUpNow(preferences, default, (_, _) => true, choice);
        Check(duplicateRun.IsCompletedSuccessfully);
        Check(!await concurrent.SendWarmup(gated, preferences, (_, _) => true, default) && gated.Reservations == 0);
        gated.Gate.SetResult();
        await firstRun;
        Check(!concurrent.Warming && gated.Calls == 1 && concurrent.WarmupHistory.Length == 1);
        Check(concurrent.WarmupHistory[0].Time == pendingRun.Time && concurrent.WarmupHistory[0].Result != "Sending…");
        Check(!await concurrent.SendWarmup(gated, preferences, (_, _) => true, default));
        Check(concurrent.CanWarmUp && gated.Reservations == 0 && concurrent.WarmupHistory.Length == 1);
        // The first quota check after a manual run may still report a fresh, full window.
        preferences.Warmups["codex"] = new(true);
        var afterManual = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 10;
        Pool[] stillFull = [full[0] with { Reset = afterManual + 18000 }];
        Check(CodexProvider.PendingWarmup(new(), stillFull, afterManual) != null);
        Check(!provider.ReserveWarmup(preferences, stillFull, afterManual));
        concurrent.UpdatePools(stillFull, afterManual);
        await concurrent.WarmUpNow(preferences, default, (_, _) => true, choice);
        Check(preferences.WarmupUntil == afterManual + 18000);
        Check(!provider.ReserveWarmup(preferences, [full[0] with { Reset = afterManual + 18120 }], afterManual + 120));
        gated.Gate = new();
        concurrent.UpdatePools([stillFull[0] with { Reset = afterManual + 18010 }], afterManual + 10);
        var autoRun = concurrent.SendWarmup(gated, preferences, (_, _) => true, default);
        Check(concurrent.Warming && !concurrent.CanWarmUp);
        Check(concurrent.WarmUpNow(preferences, default, (_, _) => true, choice).IsCompletedSuccessfully);
        gated.Gate.SetResult();
        Check(await autoRun && concurrent.CanWarmUp && gated.Calls == 3);
        var isolated = CodexProvider.IsolatedThread(choice);
        Check(isolated["ephemeral"]!.GetValue<bool>() && isolated["isolatedDynamicTools"]!.GetValue<bool>() &&
            isolated["environments"]!.AsArray().Count == 0 && isolated["dynamicTools"]!.AsArray().Count == 0 &&
            isolated["developerInstructions"]!.GetValue<string>() == "" && isolated["baseInstructions"]!.GetValue<string>() == "");
        Check(provider.Profile.Select([new("gpt-6-luna", ["high", "low", "minimal"]), new("other", ["high"])], null, null)
            == new WarmupOptions("gpt-6-luna", "minimal"));
        using var events = new StringReader("""
            {"method":"item/completed","params":{"threadId":"t","turnId":"1","item":{"type":"agentMessage","text":"OK"}}}
            {"method":"item/completed","params":{"threadId":"t","turnId":"2","item":{"type":"agentMessage","text":"wrong"}}}
            {"method":"turn/completed","params":{"threadId":"t","turn":{"id":"1","status":"completed"}}}
            """);
        Check(await CodexProvider.ReadWarmup(events, "t", "1", default) == WarmupReply.Exchange("OK"));
        using var metered = new StringReader("""
            {"method":"thread/tokenUsage/updated","params":{"threadId":"t","turnId":"1","tokenUsage":{"last":{"totalTokens":20}}}}
            {"method":"thread/tokenUsage/updated","params":{"threadId":"t","turnId":"1","tokenUsage":{"total":{"totalTokens":42,"inputTokens":38,"cachedInputTokens":10,"outputTokens":4,"reasoningOutputTokens":2},"last":{"totalTokens":22}}}}
            {"method":"thread/tokenUsage/updated","params":{"threadId":"t","turnId":"2","tokenUsage":{"total":{"totalTokens":99}}}}
            {"method":"item/completed","params":{"threadId":"t","turnId":"1","item":{"type":"agentMessage","text":"private"}}}
            {"method":"turn/completed","params":{"threadId":"t","turn":{"id":"1","status":"completed"}}}
            """);
        var measured = await CodexProvider.ReadWarmup(metered, "t", "1", default);
        Check(measured.Stored ==
            "42 tokens · Input · 38 · Cached · 10 · Output · 4 · Reasoning · 2 · Prompt: Reply OK · Reply: (not stored)");
        using var failedTurn = new StringReader("""
            {"method":"item/completed","params":{"threadId":"t","turnId":"1","item":{"type":"agentMessage","text":"OK"}}}
            {"method":"turn/completed","params":{"threadId":"t","turn":{"id":"1","status":"failed"}}}
            """);
        try { await CodexProvider.ReadWarmup(failedTurn, "t", "1", default); Check(false); }
        catch (InvalidDataException) { }
        await reading.WarmUpNow(manual, default, (state, _) => state.WarmupUntil > start, choice);
        Check(fake.Calls == 1 && !manual.Warmups["codex"].Enabled && reading.WarmupHistory.Single().Options == choice && reading.Due >= start + 10);
        await reading.WarmUpNow(manual, default, (_, _) => true, choice);
        Check(fake.Calls == 2 && reading.QuotaStatus == " · Loading" && reading.WarmupHistory[0].Result == "Unconfirmed");
        manual.Warmups["codex"] = manual.Warmups["codex"] with { Enabled = true };
        reading.UpdatePools([full[0] with { Reset = start + 17990 }], start - 10);
        reading.UpdatePools([full[0] with { Reset = start + 18000 }], start);
        Check(await reading.SendWarmup(fake, manual, (_, _) => true, default));
        var restored = JsonSerializer.Deserialize(JsonSerializer.Serialize(manual, QuotaJson.Default.Settings), QuotaJson.Default.Settings)!;
        Check(new Settings().Language == Localization.English);
        var localized = new Settings { Language = Localization.Chinese };
        var languageJson = JsonSerializer.Serialize(localized, QuotaJson.Default.Settings);
        Check(JsonSerializer.Deserialize(languageJson, QuotaJson.Default.Settings)?.Language == Localization.Chinese);
        localized.Language = "unsupported";
        State.UpgradeSettings(localized);
        Check(localized.Language == Localization.English);
        Check(restored.Warmups["codex"] == new WarmupPreferences(true, "automatic-model", "low"));
        Check(reading.WarmupHistory is [
            { Automatic: true, Result: "Prompt: Reply OK · Reply: OK", Options: { Model: "automatic-model", Effort: "low" } },
            { Automatic: false, Result: "Unconfirmed", Options.Effort: "medium" },
            { Automatic: false, Result: "Prompt: Reply OK · Reply: OK" }]);
        Check(!JsonSerializer.Serialize(manual, QuotaJson.Default.Settings).Contains("WarmupHistory"));
        reading.UseAccount(manual, "test", Enumerable.Range(0, WarmupLog.Limit)
            .Select(i => new WarmupRun(DateTimeOffset.UtcNow.AddMinutes(-i), choice, i.ToString())).ToArray());
        Check(!reading.NeedsWarmup(manual));
        reading.UpdatePools([full[0] with { Reset = start + 17990 }], start - 10);
        reading.UpdatePools([full[0] with { Reset = start + 18000 }], start);
        Check(!await reading.SendWarmup(fake, manual, (_, _) => false, default) && fake.Calls == 3);
        Check(reading.WarmupHistory.Length == WarmupLog.Limit &&
            reading.WarmupHistory[0].Result == "Skipped · Save failed" &&
            reading.WarmupHistory[^1].Result == (WarmupLog.Limit - 2).ToString());
        Console.WriteLine("Offline checks passed");
        if (Environment.GetCommandLineArgs().Contains("--agy-local"))
        {
            var source = new AgyTokens();
            var end = (await new AntigravityProvider().ReadAsync(default)).Single(p => p.WindowMinutes == 10080).Reset!.Value;
            var totals = source.History(end, default).WeeklyTokens(end);
            var reread = source.History(end, default);
            Check(reread.WeeklyTokens(end) == totals);
            Console.WriteLine($"AGY local week: {reread.Rows(UsagePeriod.Week).FirstOrDefault()?.Tokens}");
            Check(reread.Rows(UsagePeriod.Day).Sum(r => r.Tokens.Total) == reread.Rows(UsagePeriod.Month).Sum(r => r.Tokens.Total));
        }
        if (!live) return;
        var historySource = new CodexTokens();
        var localHistory = historySource.History(default);
        Console.WriteLine($"Imported {historySource.FilesRead} files");
        var secondScan = new CodexTokens();
        secondScan.History(default);
        Console.WriteLine($"Reopened {secondScan.FilesRead} changed files");
        foreach (var period in Enum.GetValues<UsagePeriod>())
        {
            var rows = localHistory.Rows(period);
            Console.WriteLine($"{period} rows={rows.Length} early={rows.Count(r => r.Early)} latest={rows.FirstOrDefault()}");
        }
        Console.WriteLine(new CodexProvider().Profile.Select(await CodexProvider.Models(default), null, null));
        foreach (var p in new IQuotaProvider[] { new CodexProvider(), new AntigravityProvider() })
        {
            var pools = await p.ReadAsync(default);
            Console.WriteLine($"{p.Name} · {pools.Length} pools");
            if (p is CodexProvider)
                foreach (var entry in new CodexTokens().Read(pools, new(), DateTimeOffset.UtcNow.ToUnixTimeSeconds(), default))
                    Console.WriteLine($"{entry.Key} local tokens: {entry.Value.Current}");
        }
    }
}
#endif
