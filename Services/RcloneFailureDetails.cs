using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Backuper.Services;

internal static partial class RcloneFailureDetails
{
    private static readonly string SharingViolation = new Win32Exception(32).Message;
    private static readonly string LockViolation = new Win32Exception(33).Message;
    private static readonly string FileNotFound = new Win32Exception(2).Message;
    private static readonly string PathNotFound = new Win32Exception(3).Message;

    internal static string? Read(string path)
    {
        if (!File.Exists(path)) return null;

        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var details = new Dictionary<string, string>();
        string? summary = null;
        var attemptFinished = false;

        while (reader.ReadLine() is { } line)
        {
            if (!TryReadEvent(line, out var level, out var message, out var item)) continue;
            if (AttemptResult().IsMatch(message))
            {
                if (level == "error")
                {
                    if (attemptFinished) details.Clear();
                    summary = message;
                    attemptFinished = true;
                }
                else
                {
                    details.Clear();
                    summary = null;
                    attemptFinished = false;
                }
                continue;
            }

            if (level == "notice" && message.StartsWith("Failed to ", StringComparison.Ordinal))
            {
                summary ??= message;
                continue;
            }
            if (level is not ("error" or "critical")) continue;
            if (attemptFinished)
            {
                details.Clear();
                summary = null;
                attemptFinished = false;
            }

            var (key, explanation) = Describe(message);
            var detail = string.IsNullOrWhiteSpace(item)
                ? Compact(explanation, 300)
                : $"{Compact(explanation, 200)}\nExample: {Compact(item, 220)}";
            details.TryAdd(key, detail);
        }

        if (details.Count > 0) return string.Join("\n\n", details.Values);
        return summary is null ? null : Compact(Describe(summary).Explanation, 400);
    }

    private static (string Key, string Explanation) Describe(string message)
    {
        bool Contains(string text) => message.Contains(text, StringComparison.OrdinalIgnoreCase);

        if (Contains(SharingViolation) || Contains(LockViolation) ||
            Contains("being used by another process") || Contains("locked a portion of the file") ||
            Contains("utilizzato da un altro processo") || Contains("sharing violation"))
        {
            return ("locked", "Windows reported that another process locked a file. Close the app using it and let Backuper retry.");
        }

        if (Contains("failed to open source object") &&
            (Contains(FileNotFound) || Contains(PathNotFound) || Contains("cannot find the file") ||
             Contains("cannot find the path") || Contains("no such file or directory") ||
             Contains("impossibile trovare il file") || Contains("impossibile trovare il percorso")))
        {
            return ("missing", "A source file or path was missing when rclone tried to read it.");
        }

        if (Contains("no such host"))
            return ("dns", "A DNS lookup failed while contacting the backup destination.");

        return ("other", message);
    }

    private static string Compact(string value, int limit)
    {
        var text = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= limit ? text : text[..limit] + "…";
    }

    private static bool TryReadEvent(string line, out string level, out string message, out string? item)
    {
        level = message = "";
        item = null;
        if (!line.StartsWith('{')) return false;
        try
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            level = ReadString(root, "level") ?? "";
            message = ReadString(root, "msg") ?? "";
            item = ReadString(root, "object");
            return message.Length > 0 && level.Length > 0;
        }
        catch (JsonException) { return false; }
    }

    private static string? ReadString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"^Attempt \d+/\d+ (?:failed|succeeded)\b", RegexOptions.CultureInvariant)]
    private static partial Regex AttemptResult();
}
