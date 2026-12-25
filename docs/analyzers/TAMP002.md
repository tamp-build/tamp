# TAMP002 — `Main` does not run the build

> Canonical URL: <https://github.com/tamp-build/tamp/blob/main/docs/analyzers/TAMP002.md>

**Default severity: error.** The project has a class that derives from `TampBuild`, and a `Main(string[])` that does not call `Execute<T>(args)`. The program compiles, starts, and ends without running a target.

## Example

```csharp
class Build : TampBuild
{
    public static int Main(string[] args) => 0;   // TAMP002: nothing is dispatched

    Target Compile => _ => _.Executes(() => DotNet.Build(s => s.SetProject(Solution)));
}
```

## The fix

```csharp
class Build : TampBuild
{
    public static int Main(string[] args) => Execute<Build>(args);

    Target Compile => _ => _.Executes(() => DotNet.Build(s => s.SetProject(Solution)));
}
```

Return the result of `Execute`: it is the exit code CI looks at.

## What is checked

- Only a static `Main` with one `string[]` parameter, and only what is written in its own body. If `Main` calls another method that calls `Execute`, the rule still reports it: call `Execute` in `Main`, or turn the rule off for that file.
- A project without any `Main` is not reported. The compiler does that itself (CS5001).
- Top-level statements are not checked.
- A library with build components and no `Main` is not reported.

## Turning it off

```ini
# .editorconfig
[build/Build.cs]
dotnet_diagnostic.TAMP002.severity = none
```

It is reported at the end of the compilation, so an editor may show it only after a build.
