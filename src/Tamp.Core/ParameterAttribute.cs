namespace Tamp;

/// <summary>
/// Marks a property or field on a <see cref="TampBuild"/> subclass as
/// receiving a build parameter. Parameter values resolve from, in order:
/// command-line argument, environment variable, the property's default.
/// </summary>
/// <remarks>
/// The member can be of any type that can be made from text, such as <c>string</c>, <c>bool</c>, a number, an enum,
/// <see cref="AbsolutePath"/> or <c>TimeSpan</c>, or an array of one: <c>--feeds a b</c> gives two items.
/// <see cref="ParameterBinder"/> has the whole list. For a sensitive value use <see cref="SecretAttribute"/>.
/// </remarks>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class ParameterAttribute : Attribute
{
    public ParameterAttribute(string? description = null) => Description = description;

    /// <summary>Human-readable description for <c>--list</c> output.</summary>
    public string? Description { get; }

    /// <summary>
    /// Override the environment-variable name. Default mapping is to convert
    /// the property name to UPPER_SNAKE_CASE (so <c>Configuration</c> maps to
    /// <c>CONFIGURATION</c>). Set this to use a different name.
    /// </summary>
    public string? EnvironmentVariable { get; init; }

    /// <summary>
    /// Override the command-line flag name. Default mapping is to convert the
    /// property name to kebab-case (so <c>Configuration</c> maps to
    /// <c>--configuration</c>). Set this to use a different name.
    /// </summary>
    public string? Name { get; init; }
}

/// <summary>
/// Marks a property or field on a <see cref="TampBuild"/> subclass as
/// receiving a sensitive value. Resolution order: environment variable
/// (which is how CI vendors hand over their secrets), the OS credential
/// store, interactive prompt.
/// </summary>
/// <remarks>
/// The decorated member's type must be <see cref="Secret"/>. A missing
/// secret matters only when a target that requires it is reached, so
/// unrelated targets do not fail because an unrelated secret is missing.
/// </remarks>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class SecretAttribute : Attribute
{
    public SecretAttribute(string? description = null) => Description = description;

    public string? Description { get; }
    public string? EnvironmentVariable { get; init; }
    public string? Name { get; init; }

    /// <summary>
    /// When <c>true</c> (default), a run asks for a value the earlier
    /// resolution legs didn't supply, on reaching a target whose
    /// <c>Requires</c> names this member. It asks only a person at a
    /// terminal: not on CI, with redirected input, or in agent mode.
    /// Set to <c>false</c> on secrets that must come from CI / a secret
    /// store.
    /// </summary>
    public bool AllowInteractivePrompt { get; init; } = true;

    /// <summary>
    /// When <c>true</c> (default), <see cref="SecretBinder.Bind"/>
    /// consults the host's OS keychain (macOS Keychain / libsecret /
    /// Windows Credential Manager) as a fallback when the environment
    /// variable isn't set. Lookup key is the secret's
    /// <see cref="EnvironmentVariable"/> (or <c>UPPER_SNAKE_CASE</c>
    /// of the member name) under the service / target name
    /// <c>tamp</c>. Set to <c>false</c> on secrets that should ONLY
    /// resolve from env (e.g. when the keychain would be stale or
    /// out-of-band).
    /// </summary>
    public bool UseKeychain { get; init; } = true;
}
