namespace Tamp;

/// <summary>
/// What a run does when a <c>Requires</c> does not hold and its expression names a <c>[Secret]</c> without a value
/// (#289): ask for it if there is someone to ask, else say how to supply it. It acts only where the target would
/// otherwise fail at that moment, so a build that gets by without the secret is never held up by a question.
/// </summary>
/// <param name="build">The build whose secrets these are.</param>
/// <param name="prompt">How to ask, or null not to.</param>
internal sealed class RequiredSecrets(TampBuild build, SecretPrompt? prompt)
{
    /// <summary>Try to make a failed requirement hold. Returns null when it does, else the failure to report.</summary>
    /// <param name="target">The target whose requirement it is.</param>
    /// <param name="expression">The requirement as written.</param>
    /// <param name="failure">Why it failed.</param>
    /// <param name="evaluate">Evaluates it again: null when it holds, else why not.</param>
    /// <param name="onEntered">Gets each secret entered, before anything else can see it; registers it for redaction.</param>
    /// <param name="cancellation">Ends the wait for an answer.</param>
    internal string? Complete(string target, string expression, string failure, Func<string?> evaluate, Action<Secret> onEntered, CancellationToken cancellation)
    {
        foreach (var missing in SecretBinder.MissingIn(build, expression))
        {
            if (prompt is null || cancellation.IsCancellationRequested) break;
            if (!missing.MayAsk) continue;

            var value = prompt.Ask($"[tamp] {target} needs {missing.Description}. Type it (hidden), or press Enter to go on without it ({missing.EnvironmentVariable}): ", cancellation);
            if (value is null) continue;
            onEntered(missing.Set(value));

            if (evaluate() is not { } still) return null;
            failure = still;
        }

        var unset = SecretBinder.MissingIn(build, expression);
        return unset.Count == 0 ? failure
            : $"{failure} ({string.Join("; ", unset.Select(m => $"secret '{m.MemberName}' has no value: set the environment variable {m.EnvironmentVariable}"))})";
    }
}

/// <summary>A <c>[Secret]</c> member without a value.</summary>
/// <param name="MemberName">The member's name.</param>
/// <param name="Description">What to call it when asking.</param>
/// <param name="EnvironmentVariable">The variable it is read from.</param>
/// <param name="MayAsk"><see cref="SecretAttribute.AllowInteractivePrompt"/>.</param>
/// <param name="Set">Gives the member a value and returns the secret made of it.</param>
internal sealed record MissingSecret(string MemberName, string Description, string EnvironmentVariable, bool MayAsk, Func<string, Secret> Set);
