using System.Text;
using System.Text.Json;

namespace AIQuota;

static class CodexLog
{
    public static JsonDocument Response(int pid, string line)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch (JsonException)
        {
            Log.Info($"Codex pid={pid} << invalid JSON chars={line.Length}");
            throw;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteFields(writer, doc.RootElement, "");
        var json = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        for (int i = 0; i < json.Length; i += 1800)
            Log.Info($"Codex pid={pid} << part={i / 1800 + 1} {json.Substring(i, Math.Min(1800, json.Length - i))}");
        return doc;
    }

    // Preserve protocol structure and quota values. Omit free text and unknown fields.
    static void WriteFields(Utf8JsonWriter writer, JsonElement value, string field)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    var key = property.Name;
                    if (field == "error" && key == "message" && property.Value.ValueKind == JsonValueKind.String)
                    {
                        writer.WriteString("category", Classify(property.Value.GetString()!));
                        continue;
                    }
                    if (field == "rateLimitsByLimitId")
                    {
                        if (!Identifier(key)) continue;
                    }
                    else if (key is not ("id" or "method" or "result" or "error" or "code" or "data" or
                        "model" or "hidden" or "supportedReasoningEfforts" or "reasoningEffort" or
                        "rateLimits" or "rateLimitsByLimitId" or "primary" or "secondary" or "limitId" or
                        "limit" or "remainingPercent" or "usedPercent" or "windowDurationMins" or "resetsAt" or
                        "platformFamily" or "platformOs" or "planType")) continue;
                    writer.WritePropertyName(key);
                    WriteFields(writer, property.Value, key);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteFields(writer, item, field);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                var text = value.GetString()!;
                if (field is "model" or "reasoningEffort" or "limitId" or "platformFamily" or "platformOs" or "planType"
                    && Identifier(text))
                    writer.WriteStringValue(text);
                else writer.WriteStringValue("[redacted]");
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    static bool Identifier(string text) => text.Length is > 0 and <= 128 &&
        !text.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) &&
        text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    public static async Task ReadOutput(StreamReader stream, int pid, bool stderr, CancellationToken token, StringBuilder? reply = null)
    {
        while (await stream.ReadLineAsync(token) is { } line)
        {
            if (!stderr && reply is { Length: <= 4096 })
            {
                if (reply.Length > 0) reply.AppendLine();
                reply.Append(line);
                if (reply.Length > 4096)
                {
                    reply.Length = 4096;
                    reply.Append('…');
                }
            }
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!stderr && line.Trim().Equals("OK", StringComparison.OrdinalIgnoreCase))
                Log.Info($"Codex pid={pid} << stdout {line.Trim()}");
            else
            {
                var kind = Classify(line);
                if (!stderr || kind != "unclassified")
                    Log.Info($"Codex pid={pid} << {(stderr ? "stderr" : "stdout")} {kind} chars={line.Length}");
            }
        }
    }

    static string Classify(string line)
    {
        foreach (var category in new[] { "unauthorized", "forbidden", "sign in", "rate limit", "quota",
            "timeout", "timed out", "unexpected argument", "not supported", "failed", "error", "warning" })
            if (line.Contains(category, StringComparison.OrdinalIgnoreCase)) return category;
        return "unclassified";
    }
}
