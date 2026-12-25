# TAMP007 — a target replaces the one from a component

> Canonical URL: <https://github.com/tamp-build/tamp/blob/main/docs/analyzers/TAMP007.md>

**Default severity: warning.** The build class has a `Target` with the same name as a target from a component interface it implements, such as `ICompile`. The one in the class wins, and the component's never runs. That may be what you want, or an accident.

## Example

```csharp
class Build : TampBuild, IDotNetPack
{
    public Target Pack => _ => _      // TAMP007: IPack already has a target Pack
        .Executes(() => { /* ... */ });
}
```

## The fix

**If you mean to replace it**, say so:

```csharp
[OverridesComponent]
public Target Pack => _ => _
    .DependsOn(nameof(ICompile.Compile))
    .Executes(() => { /* ... */ });
```

Nothing of the component's target is kept, its `DependsOn` included: write again what you still need.

**If you do not**, give your target another name.

## What is checked

- Only a target of a component that has a body in the interface. That is what a component is.
- An explicit implementation (`Target IPack.Pack => ...`) is not reported: it cannot be an accident.

See [Build components](../wiki/Build-Components.md).
