using System.IO.Compression;
using System.Reflection;
using System.Xml.Linq;
using Tamp.Tests;
using Xunit;

namespace Tamp.Core.Tests;

public sealed class PackageReadmeTests
{
    [Fact]
    public void TampCore_Manifest_Points_To_The_Packaged_Readme()
    {
        using var output = new TempDirectory();
        var project = TampBuild.RootDirectory / "src" / "Tamp.Core";
        var configuration = typeof(TampBuild).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        // The test runs on both frameworks in parallel. Isolate the nuspec as well as the package.
        // `dotnet test --framework net11.0` builds Tamp.Core for that framework only, and a full package needs the
        // assemblies of both. The readme does not depend on them, so this package leaves them and their dependencies out.
        var pack = ChildRun.Of("dotnet",
            ["pack", "Tamp.Core.csproj", "--no-build", "-c", configuration, "-o", output.Path,
             $"-p:NuspecOutputPath={output.Path}", "-p:IncludeBuildOutput=false", "-p:SuppressDependenciesWhenPacking=true"], project);
        Assert.True(pack.ExitCode == 0, pack.Report);

        using var package = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(output.Path, "*.nupkg")));
        using var manifest = package.GetEntry("Tamp.Core.nuspec")!.Open();
        var root = XDocument.Load(manifest).Root!;
        var ns = root.Name.Namespace;
        var readme = (string?)root.Element(ns + "metadata")?.Element(ns + "readme");
        Assert.Equal("README.md", readme);

        var entry = Assert.Single(package.Entries, file => file.FullName == readme);
        using var reader = new StreamReader(entry.Open());
        var text = reader.ReadToEnd();
        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.Equal(File.ReadAllText(project / "README.md"), text);
    }
}
