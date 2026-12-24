namespace Tamp.Security.Pipeline;

/// <summary>Turns an exception from a publication into the reason that goes in the receipt (#288).</summary>
/// <remarks>
/// The receipt is published, so it gets one short line: what failed, without the server's answer. The answer can be
/// large, and can repeat what was sent. It goes to the build log, with the credential removed.
/// </remarks>
internal static class PublicationFailure
{
    private const int MaxReason = 300;
    private const int MaxLogged = 4000;

    /// <summary>Write the full message to the build log and return the reason for the receipt.</summary>
    public static string Report(string what, Exception exception, Secret credential)
    {
        Console.WriteLine($"[security] {what} failed: {LogText(exception, credential)}");
        return Reason(exception, credential);
    }

    /// <summary>The full message for the build log, with <paramref name="credential"/> removed.</summary>
    public static string LogText(Exception exception, Secret credential) =>
        Shorten(Redact(exception.Message, credential), MaxLogged);

    /// <summary>One line, without the server's answer and without <paramref name="credential"/>.</summary>
    public static string Reason(Exception exception, Secret credential)
    {
        // Redact first: cutting could leave half a credential that no longer matches.
        var message = Redact(exception.Message, credential);

        // Both clients put the answer at the end of the message, after this marker.
        var body = message.IndexOf(" Body: ", StringComparison.Ordinal);
        if (body >= 0) message = message[..body];

        var lineEnd = message.AsSpan().IndexOfAny('\r', '\n');
        if (lineEnd >= 0) message = message[..lineEnd];
        message = Shorten(message.TrimEnd(' ', '.'), MaxReason);

        return exception is OperationCanceledException
            ? $"no answer in time, so the server may or may not have processed it: {message}"
            : message;
    }

    private static string Redact(string text, Secret credential)
    {
        var table = new RedactionTable();
        table.Register(credential);
        // A header is sent without surrounding white space, such as the newline of a secret read from a file.
        table.Register(credential.Derive(value => value.Trim(), credential.Name));
        return table.Redact(text);
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
