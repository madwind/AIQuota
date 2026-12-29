using System.Text.Json;

namespace AIQuota;

static class State
{
    static bool loadFailed;

    public static Settings Load()
    {
        try
        {
            return Load(UsageStore.DefaultPath, Path.Combine(AppContext.BaseDirectory, "settings.json"), Log.FileName);
        }
        catch (Exception ex)
        {
            // Do not overwrite a database we could not read with default preferences.
            loadFailed = true;
            Log.Error("Settings load", ex);
            return new();
        }
    }

    internal static Settings Load(string database, string legacyPath, string legacyLog)
    {
        using var db = new UsageStore(database);
        var stored = db.LoadSettingsData();
        var data = stored ?? (File.Exists(legacyPath) ? File.ReadAllBytes(legacyPath) : null);
        using var doc = data == null ? null : JsonDocument.Parse(data);
        var settings = doc == null ? new Settings() :
            doc.RootElement.Deserialize(QuotaJson.Default.Settings) ?? throw new JsonException();
        UpgradeSettings(settings);
        var legacy = doc != null && !doc.RootElement.TryGetProperty(nameof(Settings.Warmups), out _)
            ? doc.RootElement.Deserialize(QuotaJson.Default.LegacyWarmups) : null;
        if (stored != null && legacy == null) return settings;

        db.Begin();
        if (legacy != null)
        {
            settings.Warmups[CodexProvider.WarmupKey] = new(legacy.CodexWarmup, legacy.AutomaticModel, legacy.AutomaticEffort);
            settings.Warmups[AntigravityProvider.WarmupKey] = new(legacy.AgyWarmup, legacy.AgyModel, legacy.AgyEffort);
            foreach (var run in legacy.AgyHistory ?? [])
                db.WriteWarmup(AntigravityProvider.HistoryKey, run);
        }
        db.WriteSettings(settings);
        if (stored == null && settings.WarmupAccount is string current && File.Exists(legacyLog))
        {
            foreach (var key in settings.OtherAccounts.Keys.Append(current))
                foreach (var run in WarmupLog.ImportLegacy(legacyLog, key, settings.OtherAccounts.Count == 0))
                    db.WriteWarmup(key, run);
        }
        db.Commit();
        if (stored == null && File.Exists(legacyPath) && !File.Exists(legacyPath + ".bak"))
        {
            try { File.Move(legacyPath, legacyPath + ".bak"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error("Legacy settings backup", ex);
            }
        }
        return settings;
    }

    internal static void UpgradeSettings(Settings settings)
    {
        settings.OtherAccounts ??= new();
        settings.Cycles ??= new();

        if (settings.Language != Localization.Chinese) settings.Language = Localization.English;
        settings.Theme = settings.Theme switch
        {
            "\u6DF1\u8272" or "Dark" => "Dark",
            "\u6D45\u8272" or "Light" => "Light",
            _ => "System"
        };
        // Older versions included localized durations in quota history keys.
        foreach (var key in settings.Cycles.Keys.ToArray())
        {
            if (!key.StartsWith("Codex/", StringComparison.Ordinal)) continue;
            var updated = key.Replace(" \u5929", "d").Replace(" \u5C0F\u65F6", "h").Replace(" \u5206\u949F", "m");
            if (updated != key && settings.Cycles.Remove(key, out var cycle))
                settings.Cycles.TryAdd(updated, cycle);
        }
    }

    public static bool Save(Settings settings) => Save(settings, null, null);

    public static bool Save(Settings settings, string? historyKey, WarmupRun? run)
    {
        if (loadFailed) return false;
        try
        {
            Save(UsageStore.DefaultPath, settings, historyKey, run);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Settings save", ex);
            return false;
        }
    }

    internal static void Save(string path, Settings settings, string? historyKey, WarmupRun? run)
    {
        using var db = new UsageStore(path);
        db.Begin();
        db.WriteSettings(settings);
        if (run != null) db.WriteWarmup(historyKey ?? throw new InvalidOperationException("Missing warm-up history key"), run);
        db.Commit();
    }

    internal static WarmupRun[] Warmups(string account)
    {
        try
        {
            using var db = new UsageStore(UsageStore.DefaultPath);
            return db.Warmups(account);
        }
        catch (Exception ex)
        {
            Log.Error("Warm-up history", ex);
            return [];
        }
    }

    public static List<Pool> Observe(Settings settings, string service, Pool[] pools, long now)
    {
        List<Pool> changed = [];
        foreach (var pool in pools)
        {
            var key = service + "/" + pool.Id;
            settings.Cycles.TryGetValue(key, out var previous);
            var sent = previous?.Notified;
            // Never infer a rollover from the local clock alone or a missing timestamp.
            if (previous?.Reset is long end && end <= now && pool.Reset is long next && next > now
                && end > (sent ?? 0))
            {
                Log.Info($"{service} reset pool={pool.Id} previous={end} next={next}");
                changed.Add(pool);
                sent = end;
            }
            // A stationary duration is not a deadline for a future reset notification.
            var deadline = pool.FrozenSeconds == null ? pool.Reset : null;
            settings.Cycles[key] = new(deadline ?? previous?.Reset, pool.Remaining, sent);
        }
        return changed;
    }
}
