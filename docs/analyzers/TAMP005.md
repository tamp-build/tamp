# TAMP005 — `[FromPath]` field hides the wrapper class of the same name

> Canonical URL: <https://github.com/tamp-build/tamp/blob/main/docs/analyzers/TAMP005.md>

**Default severity: warning.** A field with `[FromPath]` or `[FromNodeModules]` has the same name as a public static class in a namespace the file imports. Inside the build class, that name now means the field.

## Example

```csharp
using Tamp.Cargo;

class Build : TampBuild
{
    [FromPath("cargo")] readonly Tool Cargo = null!;   // TAMP005: hides Tamp.Cargo.Cargo

    Target Compile => _ => _.Executes(() =>
        Cargo.Build(Cargo, s => s.SetRelease(true)));  // error: 'Tool' has no 'Build'
}
```

The compiler reports the call, not the field, and its message does not mention the class that is hidden.

## The fix

Rename the field. Names that end in `Bin`, `Tool`, `Cli` or `Exe` are never reported.

```csharp
[FromPath("cargo")] readonly Tool CargoBin = null!;

Target Compile => _ => _.Executes(() =>
    Cargo.Build(CargoBin, s => s.SetRelease(true)));
```

The name of the field does not matter to Tamp: the tool is found by the name in the attribute.

## What is checked

The `using` directives at the top of the file the field is in. `global using`, `using static` and aliases are not looked at.

[TAMP006](TAMP006.md) is the same mistake with a target.
