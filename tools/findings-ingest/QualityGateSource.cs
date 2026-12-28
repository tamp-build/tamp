using System.Text.Json.Nodes;

namespace FindingsIngest;

/// <summary>
/// Findings shows, beside a quality-gate verdict, which Sonar server attested it. The body that
/// <c>Tamp.Conformance.Quality</c> builds does not carry that (tamp-conformance#60), so this tool adds it.
/// </summary>
internal static class QualityGateSource
{
    /// <summary>
    /// The name of the server and project a verdict came from: <c>sonarcloud:&lt;projectKey&gt;</c> for SonarCloud, the
    /// form findings already stores for its own build, and <c>sonarqube:&lt;host&gt;:&lt;projectKey&gt;</c> for any
    /// other server.
    /// </summary>
    public static string For(string sonarUrl, string projectKey)
    {
        if (!Uri.TryCreate(sonarUrl, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            return $"sonarqube:{projectKey}";
        var host = uri.Host.ToLowerInvariant();
        return host == "sonarcloud.io" || host.EndsWith(".sonarcloud.io", StringComparison.Ordinal)
            ? $"sonarcloud:{projectKey}"
            : $"sonarqube:{host}:{projectKey}";
    }

    /// <summary>
    /// Returns <paramref name="body"/>, a JSON object, with <c>source</c> set to <paramref name="source"/>. A source
    /// that the body already names is kept: a later version of the library may write it itself.
    /// </summary>
    public static string AddTo(string body, string source)
    {
        if (JsonNode.Parse(body) is not JsonObject json) return body;
        if (json["source"] is JsonValue existing && existing.TryGetValue<string>(out var named) && named.Length > 0)
            return body;
        json["source"] = source;
        return json.ToJsonString();
    }
}
