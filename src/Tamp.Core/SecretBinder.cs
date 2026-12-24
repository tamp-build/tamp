using System.Reflection;

namespace Tamp;

/// <summary>
/// Resolves <c>[Secret]</c>-annotated members on a <see cref="TampBuild"/>
/// subclass. Walks the same resolution chain promised by the
/// <see cref="SecretAttribute"/> docstring: environment variable first
/// (which covers every CI vendor's store, since they all expose secrets
/// as env vars), then the OS-native credential store, then an
/// interactive prompt when a TTY is attached and the attribute opts in.
/// </summary>
/// <remarks>
/// <para>
/// Unlike <see cref="ParameterBinder"/>, secret resolution is split
/// across two phases:
/// <list type="bullet">
///   <item><b>Bind (eager)</b> — resolves from the environment, then the
///         OS credential store. Cheap; happens once at startup. Sets the
///         field and registers the value for redaction.</item>
///   <item><b>Prompt (lazy)</b> — when a run reaches a target whose
///         <c>.Requires(...)</c> does not hold and names a secret that is
///         still unset, it asks for the value on the terminal. A secret
///         that stays unset fails that target's <c>Requires</c>.</item>
/// </list>
/// </para>
/// <para>
/// All three legs are implemented. Bind does env var then
/// <see cref="OsSecretStore"/>, gated by
/// <see cref="SecretAttribute.UseKeychain"/> (default <c>true</c>);
/// the prompt needs a terminal and is gated by
/// <see cref="SecretAttribute.AllowInteractivePrompt"/> (default
/// <c>true</c>). ADR 0024 records the keychain decision.
/// </para>
/// </remarks>
public static class SecretBinder
{
    /// <summary>
    /// Eager binding: walk <c>[Secret]</c>-decorated members on
    /// <paramref name="build"/> and populate any whose env-var value is
    /// set. Already-set fields are left alone (explicit assignment in
    /// the build script wins).
    /// </summary>
    /// <param name="build">The build instance.</param>
    /// <param name="getEnv">
    /// Environment-variable lookup. Pass
    /// <see cref="Environment.GetEnvironmentVariable(string)"/> in
    /// production; pass a fake in tests.
    /// </param>
    /// <param name="onResolved">
    /// Optional callback fired once per resolved secret. Used by the
    /// runner to register the value with the redaction table and to
    /// emit CI-vendor masking instructions (e.g. <c>::add-mask::</c> on
    /// GitHub Actions). Pass <c>null</c> to skip.
    /// </param>
    /// <param name="osStore">Optional OS secret store (Keychain / libsecret / DPAPI) consulted when an env var isn't set; <c>null</c> uses the default resolution.</param>
    public static void Bind(
        TampBuild build,
        Func<string, string?> getEnv,
        Action<Secret>? onResolved = null,
        IOsSecretStore? osStore = null)
    {
        if (build is null) throw new ArgumentNullException(nameof(build));
        if (getEnv is null) throw new ArgumentNullException(nameof(getEnv));

        // Lazy default: detect the platform's keychain on first use.
        // Tests inject a fake to keep the bind path deterministic.
        osStore ??= OsSecretStore.Detect();

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = build.GetType();

        foreach (var member in EnumerateSecretMembers(type, flags))
        {
            // Don't overwrite an explicit assignment.
            if (member.GetValue(build) is not null) continue;

            var envKeys = ParameterBinder.EnvironmentKeys(member.Attribute.EnvironmentVariable, member.Name);

            // Resolution chain (in order):
            //   1. Environment variable (covers CI vendor stores; everyone has env)
            //   2. OS keychain (local dev fallback when env not set)
            //   (3. interactive prompt happens later, see MissingIn)
            var value = envKeys.Select(getEnv).FirstOrDefault(v => !string.IsNullOrEmpty(v));
            if (value is null && osStore is not null && member.Attribute.UseKeychain)
                value = envKeys.Select(osStore.TryGet).FirstOrDefault(v => !string.IsNullOrEmpty(v));

            if (value is null) continue;  // still missing — the prompt or Requires() takes it from here

            var secret = member.Assign(build, value);
            onResolved?.Invoke(secret);
        }
    }

    /// <summary>
    /// The <c>[Secret]</c> members without a value that <paramref name="expression"/> (a requirement as written) names.
    /// The expression is all there is to go by: a requirement is a delegate, and one that hides the secret behind a
    /// property or a method is not recognised.
    /// </summary>
    internal static IReadOnlyList<MissingSecret> MissingIn(TampBuild build, string expression)
        => EnumerateSecretMembers(build.GetType(), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(m => m.GetValue(build) is null && NamesIdentifier(expression, m.Name))
            .Select(m => new MissingSecret(
                m.Name,
                m.Attribute.Description ?? m.Label,
                m.Attribute.EnvironmentVariable ?? ParameterBinder.ToUpperSnakeCase(m.Name),
                m.Attribute.AllowInteractivePrompt,
                value => m.Assign(build, value)))
            .ToList();

    private static bool NamesIdentifier(string expression, string name)
    {
        static bool InWord(char c) => char.IsLetterOrDigit(c) || c == '_';
        for (var at = expression.IndexOf(name, StringComparison.Ordinal); at >= 0; at = expression.IndexOf(name, at + 1, StringComparison.Ordinal))
        {
            var end = at + name.Length;
            if ((at == 0 || !InWord(expression[at - 1])) && (end == expression.Length || !InWord(expression[end]))) return true;
        }
        return false;
    }

    /// <summary>
    /// Ask on the terminal for every <c>[Secret]</c> member that is still
    /// <c>null</c> after <see cref="Bind"/>. What is typed is not shown.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Prompting only happens when <see cref="Console.IsInputRedirected"/>
    /// is <c>false</c> (i.e. an interactive TTY) AND
    /// <see cref="SecretAttribute.AllowInteractivePrompt"/> is true on
    /// the attribute (default).
    /// </para>
    /// <para>
    /// <c>tamp</c> does not call this: a run asks for a secret only when it
    /// reaches a target that requires it. It is for a build script that wants
    /// all of them up front.
    /// </para>
    /// </remarks>
    public static void EnsureResolved(
        TampBuild build,
        Action<Secret>? onResolved = null,
        TextReader? reader = null,
        TextWriter? writer = null)
    {
        if (build is null) throw new ArgumentNullException(nameof(build));

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = build.GetType();

        foreach (var member in EnumerateSecretMembers(type, flags))
        {
            if (member.GetValue(build) is not null) continue;
            if (!member.Attribute.AllowInteractivePrompt) continue;
            if (Console.IsInputRedirected) continue;  // CI / scripted: don't block on input.

            var value = PromptForSecret(member.Attribute.Description ?? member.Label, reader, writer);
            if (string.IsNullOrEmpty(value)) continue;  // user dismissed; Requires() will fire.

            var secret = member.Assign(build, value);
            onResolved?.Invoke(secret);
        }
    }

    /// <summary>
    /// Interactive prompt. Reads a line from <paramref name="reader"/>
    /// (defaults to the keyboard, without echo) and
    /// writes the prompt to <paramref name="writer"/> (defaults to
    /// <c>Console.Out</c>). Returns the entered value, or <c>null</c>
    /// on cancel / empty input.
    /// </summary>
    internal static string? PromptForSecret(string description, TextReader? reader = null, TextWriter? writer = null)
    {
        writer ??= Console.Out;
        var question = $"[tamp] secret needed — {description}: ";
        if (reader is null) return new SecretPrompt(writer).Ask(question, BuildInterrupt.CurrentToken);

        writer.Write(question);
        writer.Flush();
        var value = reader.ReadLine();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static IEnumerable<AnnotatedMember> EnumerateSecretMembers(Type type, BindingFlags flags)
    {
        foreach (var p in type.GetProperties(flags))
        {
            var attr = p.GetCustomAttribute<SecretAttribute>(inherit: true);
            if (attr is null) continue;
            if (p.PropertyType != typeof(Secret) && p.PropertyType != typeof(Secret).MakeByRefType())
                throw new InvalidOperationException(
                    $"[Secret] requires a member of type Tamp.Secret; '{p.Name}' is {p.PropertyType.Name}.");
            if (!p.CanWrite) continue;
            if (p.GetIndexParameters().Length > 0) continue;
            yield return new AnnotatedMember(
                p.Name, attr,
                (b) => p.GetValue(b) as Secret,
                (b, v) => p.SetValue(b, v));
        }
        foreach (var f in type.GetFields(flags))
        {
            var attr = f.GetCustomAttribute<SecretAttribute>(inherit: true);
            if (attr is null) continue;
            if (f.FieldType != typeof(Secret))
                throw new InvalidOperationException(
                    $"[Secret] requires a member of type Tamp.Secret; '{f.Name}' is {f.FieldType.Name}.");
            // readonly fields are deliberately allowed (NUKE-style
            // `[Secret] readonly Secret X;` idiom); reflection writes
            // bypass the language guard.
            yield return new AnnotatedMember(
                f.Name, attr,
                (b) => f.GetValue(b) as Secret,
                (b, v) => f.SetValue(b, v));
        }
    }

    private sealed record AnnotatedMember(
        string Name,
        SecretAttribute Attribute,
        Func<object, Secret?> GetValue,
        Action<object, Secret?> SetValue)
    {
        // The Secret's display Name (the redaction label), in order:
        //   1. attr.Name (explicit override; rare)
        //   2. attr.Description (the most common case — e.g. "API token")
        //   3. member.Name (last resort programmer identifier)
        public string Label => Attribute.Name ?? Attribute.Description ?? Name;

        public Secret Assign(object build, string value)
        {
            var secret = new Secret(Label, value);
            SetValue(build, secret);
            return secret;
        }
    }
}
