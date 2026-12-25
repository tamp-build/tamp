# TAMP006 — `Target` property hides the wrapper class of the same name

> Canonical URL: <https://github.com/tamp-build/tamp/blob/main/docs/analyzers/TAMP006.md>

**Default severity: warning.** A `Target` property has the same name as a public static class in a namespace the file imports. Inside the build class, that name now means the target.

## Example

```csharp
using Tamp.GraphQLCodegen.V5;

class Build : TampBuild
{
    Target GraphQLCodegen => _ => _                       // TAMP006: hides the class GraphQLCodegen
        .Executes(() => GraphQLCodegen.Generate(...));    // means the target, not the class
}
```

## The fix

Name the target after what it does.

```csharp
Target GenerateClient => _ => _
    .Executes(() => GraphQLCodegen.Generate(...));
```

The name of a target is also what people type (`tamp GenerateClient`) and what `DependsOn` refers to. **Look for both when you rename one**, in CI files too. If the name has to stay, write the class with its namespace (`Tamp.GraphQLCodegen.V5.GraphQLCodegen.Generate(...)`) and suppress the warning for that line.

## What is checked

The `using` directives at the top of the file the property is in. `global using`, `using static` and aliases are not looked at.

[TAMP005](TAMP005.md) is the same mistake with a tool field.
