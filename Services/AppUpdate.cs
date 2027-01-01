using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace AIQuota;

sealed record AppUpdate(Version Version, string Digest)
{
    const string Package = "AIQuota-win-x64.zip";
    static readonly string[] Files = ["AIQuota.exe", "libHarfBuzzSharp.dll", "libSkiaSharp.dll", "e_sqlite3.dll"];
    static readonly HttpClient Client = new() { MaxResponseContentBufferSize = 128 * 1024 * 1024 };
    public static readonly Version Current = new(typeof(Program).Assembly.GetName().Version!.ToString(3));

    public static async Task<AppUpdate?> Check(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://api.github.com/repos/madwind/AIQuota/releases/latest");
        request.Headers.UserAgent.ParseAdd($"AIQuota/{Current}");
        using var response = await Client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        return Parse(json.RootElement, Current);
    }

    internal static AppUpdate? Parse(JsonElement release, Version current)
    {
        var tag = release.GetProperty("tag_name").GetString();
        if (tag is not ['v', ..] || !Version.TryParse(tag[1..], out var version) ||
            version.Build < 0 || version.Revision >= 0 || tag != $"v{version}")
            throw new InvalidDataException("Invalid release tag");
        if (version <= current) return null;
        var asset = release.GetProperty("assets").EnumerateArray()
            .Single(a => a.GetProperty("name").GetString() == Package);
        var digest = asset.GetProperty("digest").GetString();
        if (digest is not { Length: 71 } || !digest.StartsWith("sha256:", StringComparison.Ordinal) ||
            !digest[7..].All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid release digest");
        return new(version, digest[7..]);
    }

    internal void Extract(byte[] bytes, string folder)
    {
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Update checksum mismatch");
        using var archive = new ZipArchive(new MemoryStream(bytes));
        foreach (var file in Files)
        {
            var entry = archive.GetEntry(file);
            if (entry == null || entry.Length is <= 0 or > 256 * 1024 * 1024)
                throw new InvalidDataException(file);
            entry.ExtractToFile(Path.Combine(folder, file));
        }
    }

    public async Task Install(CancellationToken token)
    {
        var root = AppContext.BaseDirectory;
        if (!string.Equals(Environment.ProcessPath, Path.Combine(root, Files[0]), StringComparison.OrdinalIgnoreCase)
            || File.Exists(Path.Combine(root, "AIQuota.dll")))
            throw new InvalidOperationException("Install from a published AIQuota build");
        var url = $"https://github.com/madwind/AIQuota/releases/download/v{Version}/{Package}";
        var bytes = await Client.GetByteArrayAsync(url, token);
        var stage = Directory.CreateDirectory(Path.Combine(root, $".update-{Guid.NewGuid():N}"));
        try
        {
            await Task.Run(() => Extract(bytes, stage.FullName), token);
            token.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", ReplaceFiles },
                Environment =
                {
                    ["AIQUOTA_STAGE"] = stage.FullName,
                    ["AIQUOTA_PID"] = Environment.ProcessId.ToString(),
                    ["AIQUOTA_FILES"] = string.Join('|', Files),
                    ["AIQUOTA_FAILURE"] = Localization.T("Update failed. Close AIQuota and try again.")
                }
            };
            using var helper = Process.Start(start) ?? throw new InvalidOperationException();
        }
        catch
        {
            stage.Delete(true);
            throw;
        }
    }

    // The running executable and native libraries remain locked until desktop shutdown.
    internal const string ReplaceFiles = """
        $ErrorActionPreference = 'Stop'
        $stage = $env:AIQUOTA_STAGE
        $root = [IO.Path]::GetDirectoryName($stage)
        $files = $env:AIQUOTA_FILES.Split('|')
        $exe = [IO.Path]::Combine($root, $files[0])
        $parent = Get-Process -Id $env:AIQUOTA_PID -ErrorAction SilentlyContinue
        if ($parent -and !$parent.WaitForExit(120000)) { exit 1 }
        $saved = @()
        try {
            foreach ($file in $files) {
                $target = [IO.Path]::Combine($root, $file)
                [IO.File]::Replace([IO.Path]::Combine($stage, $file), $target, [IO.Path]::Combine($stage, $file + '.old'))
                $saved += $file
            }
            Start-Process -FilePath $exe -WorkingDirectory $root
        } catch {
            try {
                foreach ($file in $saved) {
                    [IO.File]::Copy([IO.Path]::Combine($stage, $file + '.old'), [IO.Path]::Combine($root, $file), $true)
                }
                Start-Process -FilePath $exe -WorkingDirectory $root
            } finally {
                Add-Type -AssemblyName System.Windows.Forms
                [System.Windows.Forms.MessageBox]::Show($env:AIQUOTA_FAILURE, 'AIQuota')
            }
        }
        [IO.Directory]::Delete($stage, $true)
        """;
}
