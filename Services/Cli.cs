using System.Diagnostics;
using System.Text;

namespace AIQuota;

sealed class WarmupStartException(Exception cause) : Exception("Could not start warm-up process", cause);
sealed class CliNotFoundException(string name) : FileNotFoundException("CLI not found", name);

static class Cli
{
    // Resolve native binaries only, including the official npm package. Never invoke a shell.
    internal static string? Resolve(string name)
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
        return null;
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

    public static async Task<T> Execute<T>(string name, string arguments, Func<Process, CancellationToken, Task<T>> read,
        CancellationToken token, string? agentDefinition = null)
    {
        DirectoryInfo directory;
        try { directory = Directory.CreateTempSubdirectory("AIQuota-"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WarmupStartException(ex);
        }
        var agents = Path.Combine(directory.FullName, ".agents", "agents");
        var agentFile = Path.Combine(agents, "aiquota-warmup.md");
        try
        {
            if (agentDefinition != null)
            {
                try
                {
                    Directory.CreateDirectory(agents);
                    await File.WriteAllTextAsync(agentFile, agentDefinition, token);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new WarmupStartException(ex);
                }
            }
            return await RunProcess(name, arguments, read, token, directory.FullName);
        }
        finally
        {
            try
            {
                if (agentDefinition != null && Directory.Exists(agents))
                {
                    File.Delete(agentFile);
                    Directory.Delete(agents);
                    Directory.Delete(Path.Combine(directory.FullName, ".agents"));
                }
                directory.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Error("Temporary directory cleanup", ex); }
        }
    }

    internal static async Task<T> RunProcess<T>(string name, string arguments,
        Func<Process, CancellationToken, Task<T>> read, CancellationToken token, string? directory = null)
    {
        var started = Environment.TickCount64;
        if (name == "codex") Log.Info($"Codex command: codex {arguments}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var executable = Resolve(name) ?? throw new CliNotFoundException(name);
        using var p = new Process { StartInfo = new ProcessStartInfo(executable, arguments)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = directory ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        }};
        try
        {
            if (!p.Start()) throw new InvalidOperationException();
        }
        catch (Exception ex) when (directory != null)
        {
            throw new WarmupStartException(ex);
        }
        using var cancel = ct.Register(() =>
        {
            Log.Info($"CLI {name} pid={p.Id} stopping reason={(token.IsCancellationRequested ? "cancelled" : "timeout")}");
            try { if (!p.HasExited) p.Kill(true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Log.Error($"CLI {name} termination", ex);
            }
        });
        try
        {
            var errors = name == "codex" ? CodexLog.ReadOutput(p.StandardError, p.Id, true, ct)
                : p.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            if (name == "agy") p.StandardInput.Close();
            var result = await read(p, ct);
            if (name != "agy") p.StandardInput.Close();
            var output = p.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct);
            await Task.WhenAll(p.WaitForExitAsync(ct), errors, output);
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
            Log.Info($"CLI {name} pid={p.Id} exitCode={p.ExitCode} elapsedMs={Environment.TickCount64 - started}");
        }
    }
}
