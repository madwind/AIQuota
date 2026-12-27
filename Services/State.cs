using System.Text.Json;

namespace AIQuota;

static class State
{
    static readonly string FileName = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIQuota", "settings.json");

    public static Settings Load()
    {
        try
        {
            var s = JsonSerializer.Deserialize(File.ReadAllBytes(FileName), QuotaJson.Default.Settings);
            if (s?.Cycles != null)
            {
                UpgradeSettings(s);
                return s;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return new();
    }

    internal static void UpgradeSettings(Settings settings)
    {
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

    public static bool Save(Settings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
            File.WriteAllBytes(FileName + ".tmp", JsonSerializer.SerializeToUtf8Bytes(settings, QuotaJson.Default.Settings));
            File.Move(FileName + ".tmp", FileName, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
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
