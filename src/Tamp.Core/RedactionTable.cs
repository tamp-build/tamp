namespace Tamp;

/// <summary>
/// Maintains the mapping from secret values to placeholder tokens used by
/// the runner to scrub log output, error messages, and dry-run renderings.
/// </summary>
/// <remarks>
/// Two-stage redaction:
///   1. <see cref="Register"/> a <see cref="Secret"/> before its value can
///      reach any logged surface; the table records value → placeholder.
///   2. <see cref="Redact"/> any candidate string before it is written to
///      a logged surface; matches against the registered values get
///      replaced with their placeholder.
///
/// A value is also found in the forms Tamp itself writes it in: with its
/// quotes escaped for a printed command line (<c>\"</c>) or an MSBuild
/// property (<c>%22</c>) or for <c>dotnet-coverage</c>, without the spaces
/// around it, and, when it has several lines, one line at a time.
/// A line shorter than six characters is only hidden as part of the whole
/// value, because on its own it cannot be told from ordinary text. A longer
/// line is hidden wherever it appears, also when it is an ordinary phrase.
///
/// Empty and blank values are not registered (every string would otherwise
/// contain the empty value as a substring). Placeholders are deterministic per
/// secret name so repeated calls produce stable redacted output.
/// </remarks>
public sealed class RedactionTable
{
    private readonly object _lock = new();
    private readonly HashSet<string> _values = new(StringComparer.Ordinal);
    // Every form of every value (SecretForms), and the same texts for a quick look.
    private readonly HashSet<string> _forms = new(StringComparer.Ordinal);
    private readonly List<(string Value, string Placeholder)> _entries = new();

    private static readonly AsyncLocal<RedactionTable?> Current = new();

    /// <summary>
    /// The table of the build in progress, from before the build object exists until the build has ended, or null. It
    /// flows like <see cref="BuildEvents"/>, but is there in every mode, a dry run and <c>--list</c> included.
    /// </summary>
    internal static RedactionTable? Ambient => Current.Value;

    /// <summary>Make this the <see cref="Ambient"/> table for this async flow; dispose restores the previous one.</summary>
    internal IDisposable Activate()
    {
        var previous = Current.Value;
        Current.Value = this;
        return new Restorer(previous);
    }

    private sealed class Restorer(RedactionTable? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }

    /// <summary>
    /// Everything the <paramref name="tables"/> know, in one table. Redacting with one after the other is not the same: a
    /// short value in the first can break up a longer one that only the second knows, and the rest of it stays visible.
    /// </summary>
    internal static RedactionTable Combine(params RedactionTable?[] tables)
    {
        var all = new RedactionTable();
        foreach (var table in tables.OfType<RedactionTable>().Distinct())
            lock (table._lock)
            {
                all._values.UnionWith(table._values);
                foreach (var entry in table._entries)
                    if (all._forms.Add(entry.Value)) all._entries.Add(entry);
            }
        all.Sort();
        return all;
    }

    /// <summary>Register a secret so its value gets redacted in subsequent <see cref="Redact"/> calls.</summary>
    public void Register(Secret secret)
    {
        if (secret is null) throw new ArgumentNullException(nameof(secret));
        var value = secret.Reveal();
        if (string.IsNullOrWhiteSpace(value)) return;  // Would match everything.
        var placeholder = $"<Secret:{secret.Name}>";
        lock (_lock)
        {
            // De-duplicate: same value re-registered keeps the first
            // placeholder we saw to avoid order-dependent output.
            if (!_values.Add(value)) return;
            foreach (var form in SecretForms.All(value))
                if (_forms.Add(form)) _entries.Add((form, placeholder));
            Sort();
        }
    }

    /// <summary>
    /// Convenience: register every secret in <paramref name="plan"/>'s
    /// <see cref="CommandPlan.Secrets"/> list.
    /// </summary>
    public void RegisterAll(CommandPlan plan)
    {
        if (plan is null) throw new ArgumentNullException(nameof(plan));
        foreach (var s in plan.Secrets) Register(s);
    }

    // Sort by descending length so that longer matches win when one
    // value is a substring of another. Without this, a short secret
    // value would steal pieces of a longer one's value.
    private void Sort() => _entries.Sort((a, b) => b.Value.Length.CompareTo(a.Value.Length));

    /// <summary>Replace every registered secret value in <paramref name="input"/> with its placeholder.</summary>
    public string Redact(string? input) => Replace(input, multiLineOnly: false);

    /// <summary>
    /// Replace only the values that span lines. For a writer that is about to split <paramref name="input"/> into lines:
    /// afterwards the short lines of such a value could not be recognised any more.
    /// </summary>
    internal string RedactMultiLine(string input) => Replace(input, multiLineOnly: true);

    private string Replace(string? input, bool multiLineOnly)
    {
        if (string.IsNullOrEmpty(input)) return input ?? string.Empty;

        // Snapshot the entries under lock; redaction itself is allocation-
        // friendly and runs against the snapshot.
        (string Value, string Placeholder)[] snapshot;
        lock (_lock) { snapshot = _entries.ToArray(); }
        if (snapshot.Length == 0) return input;

        string current = input;
        foreach (var (value, placeholder) in snapshot)
        {
            // Not a form that ends in a line break: replacing that would join two lines of output.
            if (multiLineOnly && (value[0] is '\r' or '\n' || value[^1] is '\r' or '\n' || !SecretForms.IsMultiLine(value))) continue;
            if (current.Contains(value, StringComparison.Ordinal))
                current = current.Replace(value, placeholder);
        }
        return current;
    }

    /// <summary>Number of distinct values currently registered.</summary>
    public int Count
    {
        get { lock (_lock) { return _values.Count; } }
    }
}
