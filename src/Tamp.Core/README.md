# Tamp.Core

Define build targets in a C# console project for .NET 10 or .NET 11.
Tamp.Core discovers targets, resolves their dependencies, and runs the actions
you select. The package includes the Tamp analyzers. Tool wrappers such as
Tamp.NetCli ship separately.

Start in the root of a Git repository. If you're trying this in an empty
folder, run `mkdir .tamp` first so Tamp can locate the root.

The example uses .NET 10. For .NET 11, replace `net10.0` with `net11.0`.

```sh
dotnet new console -n Build -f net10.0
dotnet add Build/Build.csproj package Tamp.Core
```

Replace `Build/Program.cs` with the following code.

```csharp
using System;
using Tamp;

class Build : TampBuild
{
    public static int Main(string[] args) => Execute<Build>(args);

    Target Hello => _ => _.Executes(() => Console.WriteLine("Hello from Tamp.Core"));
}
```

Run `dotnet run --project Build -- Hello` to print `Hello from Tamp.Core`.
Target names are case-sensitive.

See the [Tamp documentation](https://github.com/tamp-build/tamp/tree/main/docs)
for parameter binding, target dependencies, and command-line options.
