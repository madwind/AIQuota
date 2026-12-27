#if DEBUG
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Media;

namespace AIQuota;

static class Checks
{
    public static void CheckOverlay()
    {
        AppBuilder.Configure<Application>().UseWin32().UseSkia().UseHarfBuzz().SetupWithoutStarting();
        var overlay = new Overlay();
        Reading[] readings = [new(new CodexProvider()), new(new AntigravityProvider())];
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        readings[0].UpdatePools([new("codex/primary/5h", "5h", 100, now + 17970, 300)], now - 30);
        foreach (var (enabled, pending) in new[] { (false, true), (true, true), (true, false), (false, false) })
        {
            overlay.RenderData(readings, new Settings { CodexWarmup = enabled, WarmupUntil = pending ? 0 : now + 60 });
            var labels = overlay.GetLogicalDescendants().OfType<TextBlock>();
            var button = overlay.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Content, "Warm Up"));
            var color = (button.Background as ISolidColorBrush)?.Color;
            if (pending ? color != Color.Parse("#FFAD32") :
                enabled ? color != Color.Parse("#087865") : color == Color.Parse("#087865") || color == Color.Parse("#FFAD32"))
                throw new InvalidOperationException("Incorrect warm-up button color");
            overlay.Tick();
            if (labels.Count(t => t.Text == "—") != 2)
                throw new InvalidOperationException("Idle window should hide both times");
            if (labels.Any(t => t.Text == "Auto")) throw new InvalidOperationException("Unexpected Auto badge");
        }
        var sample = new Reading(new CodexProvider());
        var pool = new Pool("test", "Test", 90, null, 300);
        sample.UpdatePools([pool], now - 20);
        overlay.RenderData([sample], new Settings());
        if (overlay.GetLogicalDescendants().OfType<TextBlock>().Count(t => t.Text == "—") != 2)
            throw new InvalidOperationException("Missing reset should hide both times");
        pool = pool with { Reset = now + 3600 };
        sample.UpdatePools([pool], now);
        overlay.RenderData([sample], new Settings());
        var active = overlay.GetLogicalDescendants().OfType<TextBlock>();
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
            var hwnd = overlay.TryGetPlatformHandle()!.Handle;
            foreach (byte alpha in new byte[] { 153, 0, 255, 153 })
                if (!WindowsPlatform.SetOverlayAlpha(hwnd, alpha) || !WindowsPlatform.CheckOverlayAlpha(hwnd, alpha))
                    throw new InvalidOperationException("Could not set window alpha");
            overlay.Hide();
            if (overlay.IsVisible) throw new InvalidOperationException("Quota panel did not hide");
        }
        overlay.Close();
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
        if (selectors.Length != 2) throw new InvalidOperationException("Expected one pair of selectors");
        if (saves != 0 || controls.OfType<Button>().Any(b => Equals(b.Content, "Save")))
            throw new InvalidOperationException("Unexpected save during setup");
        selectors[0].SelectedIndex = 1;
        if (saves != 1 || prefs.AutomaticModel != null || selectors[0].SelectedIndex != 0)
            throw new InvalidOperationException("Failed save did not restore selection");
        selectors[0].SelectedIndex = 1;
        selectors[1].SelectedItem = "medium";
        controls.OfType<ToggleSwitch>().Single().IsChecked = true;
        if (!prefs.CodexWarmup || prefs.AutomaticModel != "first" || prefs.AutomaticEffort != "medium" ||
            sends != 0 || saves != 4)
            throw new InvalidOperationException("Auto-save did not persist changes independently");
        Click("Warm Up Now");
        if (submitted != new WarmupOptions("first", "medium") || saves != 4 || sends != 1)
            throw new InvalidOperationException("Unexpected manual warm-up");
        dialog.Close();
        Console.WriteLine("Overlay checks passed");
    }

    sealed class TestProvider : IQuotaProvider, IWarmupProvider
    {
        public string Name => "Test";
        public int Calls;
        public Task<Pool[]> ReadAsync(CancellationToken token) => throw new NotSupportedException();
        public bool ReserveWarmup(Settings settings, Pool[] pools, long now) => false;
        public Task<WarmupOptions> AutomaticOptions(string? model, string? effort, CancellationToken token) =>
            Task.FromResult(new WarmupOptions(model!, effort!));
        public Task WarmupAsync(CancellationToken token, WarmupOptions options) =>
            ++Calls == 1 && options == new WarmupOptions("test-model", "medium") ||
            Calls == 3 && options == new WarmupOptions("automatic-model", "low")
                ? Task.CompletedTask : Task.FromException(new IOException());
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
        Check(State.FileName == Path.Combine(AppContext.BaseDirectory, "settings.json"));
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
        Check(hover.Sample(false, 0) == 153);
        Check(hover.Sample(true, 10) == 0 && hover.Sample(true, 3009) == 0);
        Check(hover.Sample(true, 3010) == 255 && hover.Sample(true, 5000) == 255);
        Check(hover.Sample(false, 5010) == 153);
        Check(hover.Sample(true, 5020) == 0 && hover.Sample(false, 7000) == 153);
        Check(hover.Sample(true, 8020) == 0 && hover.Sample(true, 11020) == 255);
        var provider = new CodexProvider();
        var full = CodexProvider.Parse(JsonElement.Parse("""
            {"rateLimits":{"limitId":"codex","primary":{"usedPercent":0,"windowDurationMins":300,"resetsAt":19000},
             "secondary":{"usedPercent":5,"windowDurationMins":10080,"resetsAt":605800}}}
            """));
        Check(full[0].Name == "codex · 5h" && full[1].Name == "codex · 7d");
        var timer = new Reading(provider);
        timer.UpdatePools([.. full], 1000);
        Check(timer.Pools[0].FrozenSeconds == 18000 && timer.Due == 1010);
        Check(timer.Pools[1].FrozenSeconds == null);
        var used = new Reading(provider);
        used.UpdatePools([full[0] with { Remaining = 99.99m }, full[1] with { Remaining = 0 }], 1000);
        Check(used.Pools.All(p => p.FrozenSeconds == null) && used.Due == 1060);
        var history = new Settings();
        State.Observe(history, "Codex", timer.Pools, 1000);
        Check(history.Cycles["Codex/" + full[0].Id].Reset == null);
        timer.UpdatePools([full[0] with { Reset = 19009 }, full[1]], 1010);
        Check(timer.Pools[0].FrozenSeconds == 18000 && timer.Pools[1].FrozenSeconds == null);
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
        s.CodexWarmup = true;
        Check(!provider.ReserveWarmup(s, full, 1060));
        Check(!provider.ReserveWarmup(s, full, 990));
        Check(!provider.ReserveWarmup(s, [full[0] with { Remaining = 99.99m }], 1000));
        Check(!provider.ReserveWarmup(s, [full[0] with { Reset = null }], 1000));
        Check(!provider.ReserveWarmup(s, [full[0] with { WindowMinutes = null }], 1000));
        Check(!provider.ReserveWarmup(s, [full[1] with { Remaining = 100 }], 1000));
        Check(!provider.ReserveWarmup(s, [full[0], full[1] with { Remaining = 0 }], 1000));
        var blocked = new Reading(provider);
        blocked.UpdatePools([full[0], full[1] with { Remaining = 0 }], 1000);
        Check(blocked.WarmupBlocked && !blocked.SuggestWarmup(new()));
        var untouched = new Settings();
        await blocked.WarmUpNow(untouched, default, _ => true, new("test", "low"));
        Check(untouched.WarmupUntil == 0 && untouched.LastManual == null);
        blocked.UpdatePools([full[0] with { Remaining = 0 }, full[1]], 1000);
        Check(blocked.WarmupBlocked && !blocked.SuggestWarmup(new()));
        blocked.UpdatePools([.. full], 1000);
        Check(!blocked.WarmupBlocked && blocked.SuggestWarmup(new()) && !blocked.SuggestWarmup(s));
        Check(provider.ReserveWarmup(s, full, 1002));
        s = JsonSerializer.Deserialize(JsonSerializer.Serialize(s, QuotaJson.Default.Settings), QuotaJson.Default.Settings)!;
        Check(!provider.ReserveWarmup(s, [full[0] with { Reset = 19300 }], 1300));
        Check(provider.ReserveWarmup(s, [full[0] with { Reset = 37000 }], 19000));
        var agy = AntigravityProvider.Parse(JsonElement.Parse("""
            {"status":"SUCCESS","command":{"data":{"groups":[{"name":"g","buckets":[{"name":"A","id":"x","remaining_fraction":0.345,"reset_time":"2026-12-30T00:49:29Z"}]}]}}}
            """));
        Check(agy.Single().Remaining == 34.5m);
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
        Check(CodexProvider.AutomaticChoice(models, null, null) == new WarmupOptions("test-model", "low"));
        Check(CodexProvider.AutomaticChoice(models, null, "medium") == new WarmupOptions("test-model", "medium"));
        Check(CodexProvider.AutomaticChoice(models, "a-mini", "medium") == new WarmupOptions("a-mini", "medium"));
        Check(CodexProvider.AutomaticChoice(models, "missing", null) == null);
        Check(CodexProvider.AutomaticChoice(models, "a-mini", "low") == null);
        manual.AutomaticModel = "automatic-model";
        manual.AutomaticEffort = "low";
        var choice = new WarmupOptions(models[^1].Id, "medium");
        Check(CodexProvider.WarmupArguments(choice).EndsWith($"--model test-model --effort medium \"{CodexProvider.WarmupMessage}\""));
        await reading.WarmUpNow(manual, default, state => state.WarmupUntil > start, choice);
        Check(fake.Calls == 1 && !manual.CodexWarmup && manual.LastManual?.Options == choice && reading.Due >= start + 10);
        await reading.WarmUpNow(manual, default, _ => true, choice);
        Check(fake.Calls == 2 && reading.Status == " · Warm-up failed");
        Check(await reading.SendWarmup(fake, manual, _ => true, default));
        var restored = JsonSerializer.Deserialize(JsonSerializer.Serialize(manual, QuotaJson.Default.Settings), QuotaJson.Default.Settings)!;
        Check(restored.AutomaticModel == "automatic-model" && restored.AutomaticEffort == "low");
        Check(restored.LastAutomatic is { Result: "Completed", Options: { Model: "automatic-model", Effort: "low" } });
        Check(restored.LastManual is { Result: "Failed", Options.Effort: "medium" });
        Check(!await reading.SendWarmup(fake, manual, _ => false, default) && fake.Calls == 3);
        Console.WriteLine("Offline checks passed");
        if (!live) return;
        var last = (await CodexProvider.Models(default))[^1];
        Console.WriteLine(CodexProvider.WarmupArguments(new(last.Id, last.PreferredEffort)));
        foreach (var p in new IQuotaProvider[] { new CodexProvider(), new AntigravityProvider() })
        {
            var pools = await p.ReadAsync(default);
            Console.WriteLine($"{p.Name} · {pools.Length} pools");
        }
    }
}
#endif
