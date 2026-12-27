using System.Diagnostics;
using System.Text;

namespace AIQuota;

static class Cli
{
    // Resolve native binaries only, including the official npm package. Never invoke a shell.
    static string Resolve(string name)
    {
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var dir = entry.Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            var exe = Path.Combine(dir, name + (OperatingSystem.IsWindows() ? ".exe" : ""));
            if (File.Exists(exe)) return exe;
            if (name != "codex" || !OperatingSystem.IsWindows()) continue;
            var npm = Path.Combine(dir, "node_modules/@openai/codex/node_modules/@openai/codex-win32-x64/vendor/x86_64-pc-windows-msvc");
            foreach (var sub in new[] { "bin", "codex" })
                if (File.Exists(exe = Path.Combine(npm, sub, "codex.exe"))) return exe;
        }
        throw new FileNotFoundException();
    }

    public static async Task<Pool[]> Run(string name, string arguments,
        Func<Process, CancellationToken, Task<Pool[]>> read, CancellationToken token)
    {
        var pools = await RunProcess(name, arguments, read, token);
        Validate(pools);
        return pools;
    }

    internal static void Validate(Pool[] pools)
    {
        if (pools.Length == 0) throw new InvalidDataException("No quota data");
        var ids = new HashSet<string>(pools.Length, StringComparer.Ordinal);
        foreach (var pool in pools)
        {
            if (pool.Remaining is < 0 or > 100 || !ids.Add(pool.Id))
                throw new InvalidDataException("Invalid percentage or duplicate quota ID");
        }
    }

    public static async Task Execute(string name, string arguments, CancellationToken token)
    {
        var directory = Directory.CreateTempSubdirectory("AIQuota-");
        try
        {
            await RunProcess<object?>(name, arguments, null, token, directory.FullName);
        }
        finally
        {
            try { directory.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static async Task<T> RunProcess<T>(string name, string arguments,
        Func<Process, CancellationToken, Task<T>>? read, CancellationToken token, string? directory = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var p = Process.Start(new ProcessStartInfo(Resolve(name), arguments)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = directory ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        }) ?? throw new InvalidOperationException();
        using var cancel = ct.Register(() =>
        {
            try { if (!p.HasExited) p.Kill(true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        try
        {
            var errors = p.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            if (name == "agy") p.StandardInput.Close();
            var result = read == null ? default! : await read(p, ct);
            if (name != "agy") p.StandardInput.Close();
            await Task.WhenAll(p.WaitForExitAsync(ct), errors, p.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct));
            if (p.ExitCode != 0) throw new InvalidDataException();
            return result;
        }
        finally
        {
            if (!p.HasExited)
            {
                try { p.Kill(true); } catch (InvalidOperationException) { }
                await p.WaitForExitAsync();
            }
        }
    }
}
