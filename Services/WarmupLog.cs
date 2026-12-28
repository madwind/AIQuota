using System.Globalization;
using System.Text.RegularExpressions;

namespace AIQuota;

static partial class WarmupLog
{
    const string LegacyPrompt = "Reply only OK. Do not use tools.";
    internal const int Limit = 20;

    internal static string Exchange(string reply, bool forLog = false)
    {
        var text = string.IsNullOrWhiteSpace(reply) ? "(no output)" :
            forLog && !reply.Equals("OK", StringComparison.OrdinalIgnoreCase) ? "(not stored)" : reply;
        return $"Prompt: {CodexProvider.WarmupMessage} · Reply: {text}";
    }


    [GeneratedRegex(@"^(\S+) \[\d+:\d+\] \[Warmup\] INFO (Manual|Automatic) warm-up (?:account=(\S+) started=(\S+) )?model=(\S*) effort=(\S*) result=(.+)$")]
    private static partial Regex Activity();

    internal static WarmupRun[] ImportLegacy(string path, string account, bool includeLegacy)
    {
        var runs = new Dictionary<DateTimeOffset, WarmupRun>();
        DateTimeOffset? legacyStart = null;
        DateTimeOffset? pending = null;
        string? command = null, reply = null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (!line.Contains("] [Warmup] INFO ", StringComparison.Ordinal)) continue;
                // Earlier builds logged the command and filtered stdout between two activity entries.
                if (line.Contains("] INFO Codex command: codex exec ", StringComparison.Ordinal))
                {
                    command = line;
                    reply = null;
                    continue;
                }
                if (command != null && line.Contains(" << stdout ", StringComparison.Ordinal))
                {
                    var output = line.Split(" << stdout ")[^1];
                    reply = reply == null && output.Equals("OK", StringComparison.OrdinalIgnoreCase) ? output : "";
                    continue;
                }
                if (includeLegacy && line.EndsWith(" warm-up started", StringComparison.Ordinal))
                {
                    legacyStart = null;
                    continue;
                }
                var match = Activity().Match(line);
                if (!match.Success) continue;
                var fields = match.Groups;
                var legacy = !fields[3].Success;
                if (legacy ? !includeLegacy : fields[3].Value != account)
                {
                    pending = null;
                    continue;
                }
                if (!DateTimeOffset.TryParseExact(fields[legacy ? 1 : 4].Value, "O",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) continue;
                var result = fields[7].Value;
                if (legacy)
                {
                    // Older builds logged Unconfirmed immediately before dispatch.
                    time = legacyStart ?? time;
                    legacyStart = result == "Unconfirmed" ? time : null;
                }
                var options = fields[5].Length == 0 ? null : new WarmupOptions(fields[5].Value, fields[6].Value);
                if (result.StartsWith("Sent · ", StringComparison.Ordinal))
                {
                    if (pending == time && options != null && command != null &&
                        command.EndsWith($"--model {options.Model} --effort {options.Effort} \"{LegacyPrompt}\"", StringComparison.Ordinal))
                        result = $"Prompt: {LegacyPrompt} · Reply: {(string.IsNullOrEmpty(reply) ? "(not stored)" : reply)}";
                    else if (runs.TryGetValue(time, out var prior) && prior.Result.StartsWith("Prompt: ", StringComparison.Ordinal))
                        continue;
                    else result = "Reply not recorded";
                }
                pending = result == "Unconfirmed" ? time : null;
                command = reply = null;
                runs[time] = new(time, options, result, fields[2].Value == "Automatic");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Missing or locked logs must not block quota checks.
        }
        return runs.Values.OrderByDescending(run => run.Time).Take(Limit).ToArray();
    }
}
