# TAMP004 — `Secret.Reveal()` outside an approved context

> Canonical URL: <https://github.com/tamp-build/tamp/blob/main/docs/analyzers/TAMP004.md>

**Default severity: warning.** `Reveal()` returns the secret as plain text. Tamp redacts the values it knows about in what it prints; once the text is in a string of your own, in a file, or in a request, that protection depends on you.

## Example

```csharp
class Build : TampBuild
{
    [Secret("API token")] readonly Secret Token = null!;

    Target Show => _ => _.Executes(() =>
        Console.WriteLine("token: " + Token.Reveal()));   // TAMP004
}
```

## The fix

| You want to | Use |
|---|---|
| Mention the secret in a message | `Token.ToString()`, which is `<Secret:API token>` |
| Pass it to a tool | The wrapper's setter that takes a `Secret`; it also registers the value for redaction |
| Send a form of it, such as a Basic header | `Token.Derive(value => ...)`, which gives a new `Secret`; put both in `CommandPlan.Secrets` |
| Write a wrapper of your own | A settings class (below) |

## Where it is allowed

- In a class whose name ends in `Settings` or `SettingsBase`, or that derives from `Tamp.WrapperSettingsBase`.
- In test code: a class whose name ends in `Tests`, or a namespace that contains `.Tests`.
- In Tamp's own code: the namespaces `Tamp` and `Tamp.Core`, and those that begin with `Tamp.Cli`, `Tamp.NetCli.V` or `Tamp.Http`.

## Severity

```ini
# .editorconfig
[*.cs]
dotnet_diagnostic.TAMP004.severity = error
```

If one call is right as it is, for example for an SDK that takes only a string, suppress that one and say why:

```csharp
#pragma warning disable TAMP004 // the SDK takes a string; it is not logged
var client = new VendorClient(Token.Reveal());
#pragma warning restore TAMP004
```
