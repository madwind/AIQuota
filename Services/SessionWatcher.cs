using System.Collections.Concurrent;

namespace AIQuota;

// Coalesce writes until the next UI timer tick. Never parse files on the watcher thread.
sealed class SessionWatcher : IDisposable
{
    readonly ConcurrentDictionary<string, byte> pending = new(StringComparer.OrdinalIgnoreCase);
    FileSystemWatcher? watcher;
    volatile bool failed;
    public bool Active => watcher != null && !failed;

    public void Start(string home)
    {
        if (Active) return;
        Dispose();
        var path = Path.Combine(home, "sessions");
        if (!Directory.Exists(path)) return;
        try
        {
            failed = false;
            watcher = new FileSystemWatcher(path, "*.jsonl")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Created += Changed;
            watcher.Changed += Changed;
            watcher.Renamed += Changed;
            watcher.Error += (_, _) => failed = true;
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            Dispose();
            Log.Info($"Codex session monitoring unavailable ({ex.GetType().Name})");
        }
    }

    void Changed(object sender, FileSystemEventArgs args) => pending.TryAdd(args.FullPath, 0);

    public string[] Drain()
    {
        if (pending.IsEmpty) return [];
        return pending.Keys.Where(path => pending.TryRemove(path, out _)).ToArray();
    }

    public void Dispose()
    {
        watcher?.Dispose();
        watcher = null;
        pending.Clear();
    }
}
