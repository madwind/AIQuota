using System.Threading.Channels;

namespace AIQuota;

static class Log
{
    internal const long Limit = 5 * 1024 * 1024;
    internal static string FileName { get; set; } = Path.Combine(AppContext.BaseDirectory, "AIQuota.log");
    static readonly Channel<string> Lines = Channel.CreateBounded<string>(2048);
    static readonly Task Writer = Drain();
    static int dropped;

    internal enum Category { System, Codex, Warmup }
    static readonly AsyncLocal<Category> Current = new();

    // Preserve the category across Task.Run and asynchronous CLI callbacks.
    internal sealed class Scope : IDisposable
    {
        readonly Category previous = Current.Value;
        public Scope(Category category) => Current.Value = category;
        public void Dispose() => Current.Value = previous;
    }

    public static void Warmup(string message) => Info(message, Category.Warmup);
    public static void Info(string message, Category? category = null) => Write("INFO", message, category);

    // Exception messages may contain CLI output, paths or credentials.
    public static void Error(string operation, Exception error)
    {
        var trace = error.StackTrace?.Split('\n').Take(6) ?? [];
        Write("ERROR", $"{operation} {error.GetType().Name} 0x{error.HResult:X8} " +
            string.Join(" <- ", trace.Select(frame => frame.Split(" in ")[0].Trim())));
    }

    static void Write(string level, string message, Category? category = null)
    {
        if (message.Length > 2048) message = message[..2048] + "…";
        var prefix = $"{DateTimeOffset.Now:O} [{Environment.ProcessId}:{Environment.CurrentManagedThreadId}]";
        var line = $"{prefix} [{category ?? Current.Value}] {level} {message.ReplaceLineEndings(" ")}";
        if (!Lines.Writer.TryWrite(line)) Interlocked.Increment(ref dropped);
    }

    static async Task Drain()
    {
        await foreach (var line in Lines.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var missed = Interlocked.Exchange(ref dropped, 0);
            if (missed > 0) Append(FileName, $"{DateTimeOffset.Now:O} [{Environment.ProcessId}:{Environment.CurrentManagedThreadId}] [System] WARN Log queue full, dropped={missed}");
            Append(FileName, line);
        }
    }

    internal static void Append(string path, string line, long limit = Limit)
    {
        try
        {
            var entry = line + Environment.NewLine;
            var bytes = System.Text.Encoding.UTF8.GetBytes(entry);
            using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            if (file.Length + bytes.Length > limit)
            {
                // Keep complete UTF-8 lines from the newest half of the file.
                var keep = Math.Clamp(limit - bytes.Length, 0, limit / 2);
                var tail = new byte[(int)keep];
                file.Position = file.Length - keep;
                file.ReadExactly(tail);
                var newline = Array.IndexOf(tail, (byte)'\n');
                file.Position = 0;
                if (newline >= 0) file.Write(tail.AsSpan(newline + 1));
                file.SetLength(file.Position);
            }
            else file.Position = file.Length;
            file.Write(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A locked file or full disk must not interrupt quota monitoring.
        }
    }

    public static void Stop()
    {
        Lines.Writer.TryComplete();
        Writer.Wait(TimeSpan.FromSeconds(2));
    }
}
