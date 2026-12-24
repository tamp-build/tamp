using System.Text.Json;

namespace Tamp.Migrate.Report;

// Self-contained like Verify/VerifyReport.cs: `tamp mcp` in Tamp.Cli links it.

/// <summary>
/// <c>tamp-migration.json</c> as it is on disk. "There is none" and "there is one that can't be read" are different
/// answers: the second may hold the only record of the NUKE target graph.
/// </summary>
/// <param name="Exists">There is a file there.</param>
/// <param name="Text">Its content, when it is a readable JSON object; null otherwise.</param>
/// <param name="Problem">Why it could not be read; null when there is none or it was.</param>
internal sealed record ReportFile(bool Exists, string? Text, string? Problem)
{
    public const string Name = "tamp-migration.json";

    public static ReportFile Open(string path)
    {
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new(false, null, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(true, null, "it is locked or can't be opened"); }

        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return new(true, null, "it is not a migration report");
            ReadEveryString(document.RootElement);
            return new(true, text, null);
        }
        catch (JsonException ex)
        {
            return new(true, null, $"it is not valid JSON (line {(ex.LineNumber ?? 0) + 1}): a merge conflict, perhaps");
        }
        catch (InvalidOperationException) { return new(true, null, "it holds text that is not valid Unicode"); }
    }

    // JSON can escape half of a surrogate pair. It parses, and throws only when that string is read.
    private static void ReadEveryString(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                _ = e.GetString();
                break;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray()) ReadEveryString(item);
                break;
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    _ = p.Name;
                    ReadEveryString(p.Value);
                }
                break;
        }
    }
}
