using System.Text.Json;

namespace Tamp.Sarif;

/// <summary>Reads the members of a run that have no property of their own. What has the wrong type counts as not given.</summary>
internal static class SarifRunMembers
{
    /// <summary>The elements of an array of the run, each as <paramref name="read"/> gives it; empty when there is none.</summary>
    public static T[] ReadArray<T>(this SarifRun run, string name, Func<JsonElement, T> read) =>
        run.Member(name) is { ValueKind: JsonValueKind.Array } array ? [.. array.EnumerateArray().Select(read)] : [];

    public static JsonElement Member(this SarifRun run, string name) =>
        run.AdditionalProperties is { } members && members.TryGetValue(name, out var member) ? member : default;

    public static JsonElement Member(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var member) ? member : default;

    /// <summary>A string that is not empty, or null.</summary>
    public static string? Text(this JsonElement element, string name) =>
        element.Member(name) is { ValueKind: JsonValueKind.String } member && member.GetString() is { Length: > 0 } text ? text : null;

    /// <summary>A position in an array, or null when it is not set. -1 means the same (§3.7.4).</summary>
    public static int? AsIndex(this JsonElement element) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var index) && index >= 0 ? index : null;
}
