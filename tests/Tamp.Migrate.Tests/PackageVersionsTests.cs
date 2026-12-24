using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// Package versions under Central Package Management (#285): where the migrated project's go, by how the NUKE project had
/// them, and that a file other projects can use is not written. <see cref="BuildStartTests"/> restores and starts such builds.
/// </summary>
public sealed class PackageVersionsTests
{
    private static readonly MigrationMapping Mapping = MigrationMapping.LoadEmbedded();

    private const string Shared = "Directory.Packages.props";
    private const string Near = "build/Directory.Packages.props";
    private const string Csproj = "build/_build.csproj";
    private const string On = "  <PropertyGroup>\n    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>\n  </PropertyGroup>\n";
    private const string Nukes = "<PackageVersion Include=\"Nuke.Common\" Version=\"9.0.4\" />";
    private const string Import = "  <Import Project=\"$([MSBuild]::GetPathOfFileAbove('Directory.Packages.props', '$(MSBuildThisFileDirectory)../'))\" />\n";

    private const string CentralReferences = "    <PackageReference Include=\"Tamp.Core\" />\n    <PackageReference Include=\"Tamp.NetCli.V10\" />\n";
    private const string OwnReferences = "    <PackageReference Include=\"Tamp.Core\" Version=\"1.21.2\" />\n    <PackageReference Include=\"Tamp.NetCli.V10\" Version=\"1.21.2\" />\n";
    private const string Versions = "    <PackageVersion Include=\"Tamp.Core\" Version=\"1.21.2\" />\n    <PackageVersion Include=\"Tamp.NetCli.V10\" Version=\"1.21.2\" />\n";

    private static string Project(string nuke, string more = "") =>
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n\n  <ItemGroup>\n    <PackageReference Include=\"Other\" />\n"
        + $"    <PackageReference Include=\"Nuke.Common\"{nuke} />\n  </ItemGroup>\n{more}</Project>\n";

    private static string Packages(string head, params string[] items) =>
        $"<Project>\n{head}  <ItemGroup>\n    <PackageVersion Include=\"Other\" Version=\"1.0.0\" />\n{string.Concat(items.Select(i => $"    {i}\n"))}  </ItemGroup>\n</Project>\n";

    // The migrated files. A second run changes none of them.
    private static (Dictionary<string, string> Files, MigrationResult Result) Migrate(params (string Path, string Text)[] files)
    {
        const string Build = "using Nuke.Common;\nusing static Nuke.Common.Tools.DotNet.DotNetTasks;\n\nclass Build : NukeBuild\n{\n    public static int Main() => Execute<Build>(x => x.A);\n    Target A => _ => _.Executes(() => DotNetRestore());\n}\n";
        var (after, result) = Once(files.Append(("build/Build.cs", Build)).ToDictionary(f => f.Item1, f => f.Item2));
        var (again, second) = Once(after);
        Assert.Equal(after, again);
        Assert.Empty(second.Report.ChangedFiles);
        return (after, result);

        static (Dictionary<string, string>, MigrationResult) Once(Dictionary<string, string> files)
        {
            var result = new NukeMigrator(Mapping, new MigrationOptions(TampVersion: "1.21.2")).Migrate(
                files.Where(f => f.Key.EndsWith(".cs", StringComparison.Ordinal)).Select(f => new SourceFile(f.Key, f.Value)).ToList(), files.Keys, files.GetValueOrDefault);
            var after = new Dictionary<string, string>(files);
            foreach (var f in result.Files) after[f.Path] = f.Text;
            foreach (var g in result.Generated) after[g.Path] = g.Text;
            return (after, result);
        }
    }

    private static string Marker(MigrationResult result) => Assert.Single(result.Report.Sites, s => s.RuleId == "boilerplate.build-project").Marker!;

    [Fact]
    public void Versions_From_A_Shared_File_Go_Into_The_Project_And_The_File_Is_Not_Changed()
    {
        var shared = Packages(On, Nukes, "<PackageVersion Include=\"Nuke.Components\" Version=\"9.0.4\" />");
        var (files, result) = Migrate((Shared, shared), (Csproj, Project("")));

        Assert.Equal(shared, files[Shared]);
        Assert.Contains($"  <ItemGroup>\n    <PackageReference Include=\"Other\" />\n{CentralReferences}  </ItemGroup>\n\n  <ItemGroup>\n{Versions}  </ItemGroup>\n", files[Csproj], StringComparison.Ordinal);
        Assert.Contains($"`{Shared}` {ProjectUsings.SharedNote}", Marker(result), StringComparison.Ordinal);
        Assert.Contains("still has a PackageVersion for Nuke.Common, Nuke.Components: ", Marker(result), StringComparison.Ordinal);
        Assert.Contains($"(boilerplate.build-project): {Marker(result)} -->", files[Csproj], StringComparison.Ordinal);
        Assert.Contains("still has a PackageVersion for Nuke.Common, Nuke.Components: ", Assert.Single(result.Warnings), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void In_The_Build_Directorys_Own_File_Tamps_Replace_Nukes_And_Nothing_Else_Changes(string eol)
    {
        const string Before = "<Project>\n" + On + "  <!-- a -->\n  <ItemGroup   Label='x'>\n    <PackageVersion Include='Other'\n       Version='1.0.0'/>\n    <PackageVersion Include='Nuke.Common' Version='9.0.4'/> <!-- b -->\n"
            + "    <PackageVersion Include='Nuke.Components' Version='9.0.4'></PackageVersion>\n  </ItemGroup>\n</Project>\n\n";
        const string After = "<Project>\n" + On + "  <!-- a -->\n  <ItemGroup   Label='x'>\n    <PackageVersion Include='Other'\n       Version='1.0.0'/>\n    <PackageVersion Include=\"Tamp.Core\" Version=\"1.21.2\" />\n"
            + "    <PackageVersion Include=\"Tamp.NetCli.V10\" Version=\"1.21.2\" /> <!-- b -->\n  </ItemGroup>\n</Project>\n\n";
        var (files, result) = Migrate((Shared, Packages(On)), (Near, Before.ReplaceLineEndings(eol)), (Csproj, Project("")));

        Assert.Equal(After.ReplaceLineEndings(eol), files[Near]);
        Assert.Contains(CentralReferences, files[Csproj], StringComparison.Ordinal);
        Assert.DoesNotContain("<PackageVersion", files[Csproj], StringComparison.Ordinal);
        Assert.Contains(result.Report.OtherChangedFiles, o => o.File == Near && o.Change.Contains("PackageVersion", StringComparison.Ordinal));
        Assert.Contains($"it is in `{Near}`.", Marker(result), StringComparison.Ordinal);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void A_Nearer_File_That_Imports_The_Shared_One_Leaves_It_Shared()
    {
        var (shared, near) = (Packages(On, Nukes), $"<Project>\n{Import}</Project>\n");
        var (files, result) = Migrate((Shared, shared), (Near, near), (Csproj, Project("")));

        Assert.Equal((shared, near), (files[Shared], files[Near]));
        Assert.Contains(Versions, files[Csproj], StringComparison.Ordinal);
        Assert.Contains($"`{Shared}` {ProjectUsings.SharedNote}", Marker(result), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Version_Of_Nukes_Under_A_Condition_Is_No_Place_For_Tamps()
    {
        var (files, _) = Migrate((Near, Packages(On, Nukes.Replace(" />", " Condition=\"'$(A)' == 'x'\" />", StringComparison.Ordinal))), (Csproj, Project("")));

        Assert.Equal(Packages(On), files[Near]);
        Assert.Contains(Versions, files[Csproj], StringComparison.Ordinal);
    }

    [Fact]
    public void Versions_In_The_Project_Itself_Stay_There()
    {
        var (files, result) = Migrate((Shared, Packages(On)), (Csproj, Project("", $"  <ItemGroup>\n    {Nukes}\n  </ItemGroup>\n")));

        Assert.Contains(Versions, files[Csproj], StringComparison.Ordinal);
        Assert.DoesNotContain("Include=\"Nuke.", files[Csproj], StringComparison.Ordinal);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void A_Package_The_Shared_File_Has_A_Version_For_Gets_No_Second_One()
    {
        var (files, _) = Migrate((Shared, Packages(On, Nukes, "<PackageVersion Include=\"Tamp.Core\" Version=\"1.21.0\" />")), (Csproj, Project("")));

        Assert.Contains(CentralReferences, files[Csproj], StringComparison.Ordinal);
        Assert.Contains("  <ItemGroup>\n    <PackageVersion Include=\"Tamp.NetCli.V10\" Version=\"1.21.2\" />\n  </ItemGroup>\n", files[Csproj], StringComparison.Ordinal);
    }

    [Fact]
    public void A_VersionOverride_Stays_One()
    {
        var shared = Packages(On, Nukes);
        var (files, result) = Migrate((Shared, shared), (Csproj, Project(" VersionOverride=\"9.0.4\"")));

        Assert.Equal(shared, files[Shared]);
        Assert.Contains(OwnReferences.Replace("Version=", "VersionOverride=", StringComparison.Ordinal), files[Csproj], StringComparison.Ordinal);
        Assert.DoesNotContain("<PackageVersion", files[Csproj], StringComparison.Ordinal);
        Assert.Contains("VersionOverride, as NUKE's had", Marker(result), StringComparison.Ordinal);
    }

    /// <summary>A version on NUKE's reference restores only where versions are not central, whatever the files seem to say.</summary>
    [Theory]
    [InlineData(Shared, null)] // the project opted out
    [InlineData(Near, null)] // the nearer file did, or has nothing in it
    [InlineData(null, null)]
    [InlineData(null, "<Project>\n  <ItemGroup>\n    <PackageReference Update=\"Nuke.Common\" Version=\"9.0.4\" />\n  </ItemGroup>\n</Project>\n")] // versions from Update items
    public void A_Build_Project_Without_Central_Versions_Keeps_Its_Own(string? at, string? targets)
    {
        var before = new List<(string, string)> { (Csproj, Project(targets is null ? " Version=\"9.0.4\"" : "")) };
        if (at is not null) before.Add((Shared, Packages(On, Nukes)));
        if (at == Near) before.Add((Near, "<Project />\n"));
        if (targets is not null) before.Add(("Directory.Build.targets", targets));
        var (files, result) = Migrate([.. before]);

        Assert.All(before.Where(f => f.Item1 != Csproj), f => Assert.Equal(f.Item2, files[f.Item1]));
        Assert.Contains(OwnReferences, files[Csproj], StringComparison.Ordinal);
        Assert.DoesNotContain("<PackageVersion", files[Csproj], StringComparison.Ordinal);
        Assert.Equal(Mapping.Rules.Single(r => r.Id == "boilerplate.build-project").Marker, Marker(result));
        Assert.Empty(result.Warnings);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void Without_A_Reference_To_Go_By_The_Switch_Decides(string central, bool isCentral)
    {
        var (files, _) = Migrate((Shared, Packages(On)), (Near, $"<Project>\n{Import}{On.Replace("true", central, StringComparison.Ordinal)}</Project>\n"), (Csproj, "<Project Sdk=\"Microsoft.NET.Sdk\">\n</Project>\n"));

        Assert.Equal(isCentral, files[Csproj].Contains(Versions, StringComparison.Ordinal));
        Assert.Contains(isCentral ? CentralReferences : OwnReferences, files[Csproj], StringComparison.Ordinal);
    }
}
