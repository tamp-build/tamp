using System.Text.Json.Nodes;

namespace FindingsIngest;

/// <summary>
/// Findings shows, beside a quality-gate verdict, which Sonar server attested it. The body that
/// <c>Tamp.Conformance.Quality</c> 0.1.0 builds does not carry that (tamp-conformance#60), so this tool adds it,
/// in the form the library writes from 0.6.1.
/// </summary>
internal static class QualityGateSource
{
    // Findings stores the source in a 256-character column and does not truncate it; a longer value would cost
    // the whole verdict.
    private const int MaxLength = 256;

    /// <summary>
    /// The name of the server and project a verdict came from: <c>sonarcloud:&lt;projectKey&gt;</c> for SonarCloud, the
    /// form findings already stores for its own build, and <c>sonarqube:&lt;host[:port]&gt;:&lt;projectKey&gt;</c>
    /// for any other server. The port appears only when it is not the scheme's default. Host and port only: a URL
    /// can carry credentials, and this string is stored and displayed.
    /// </summary>
    public static string For(string sonarUrl, string projectKey)
    {
        var source = !Uri.TryCreate(sonarUrl, UriKind.Absolute, out var uri) || uri.Host.Length == 0 ? $"sonarqube:{projectKey}"
            : uri.Host == "sonarcloud.io" ? $"sonarcloud:{projectKey}"
            : $"sonarqube:{uri.Authority}:{projectKey}";
        return source.Length > MaxLength ? source[..MaxLength] : source;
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
