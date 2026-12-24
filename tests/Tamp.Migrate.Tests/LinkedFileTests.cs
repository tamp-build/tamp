using System.Text.Json;
using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Tamp.Migrate.Verify;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// The migration writes inside the build directory only, and a path says where a file is only when there is no link in it.
/// A file that a link leads out to is read and never written: it is named, and what it still has of NUKE's is accounted for
/// in the build directory.
/// </summary>
public sealed class LinkedFileTests : IDisposable
{
    private const string Build = "using Nuke.Common;\nclass Build : NukeBuild\n{\n    public static int Main() => Execute<Build>(x => x.A);\n    Target A => _ => _.Executes(() => { });\n}\n";
    private const string Shared = "using Nuke.Common;\nusing Nuke.Common.IO;\npublic static class Shared { public static AbsolutePath P => NukeBuild.RootDirectory / \"x\"; }\n";
    private const string Usings = "<Project>\n  <ItemGroup>\n    <Using Include=\"Nuke.Common\" />\n  </ItemGroup>\n</Project>\n";

    private readonly string _temp = PhysicalPath.Of(Directory.CreateTempSubdirectory("tamp-migrate-linked-").FullName);
    private readonly List<string> _links = [];

    private string Root => Path.Combine(_temp, "repo");
    private string Outside => Path.Combine(_temp, "outside");

    public LinkedFileTests()
    {
        Write("repo/build/Build.cs", Build);
        Write("repo/build/_build.csproj", Project(" Version=\"9.0.4\""));
    }

    public void Dispose()
    {
        // The link, not what it leads to; the newest first, because Linux doesn't delete one that leads nowhere any more.
        foreach (var link in _links.AsEnumerable().Reverse()) Directory.Delete(link);
        try { Directory.Delete(_temp, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the OS temp directory */ }
    }

    private static string Project(string version, string body = "") =>
        $"<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n  <ItemGroup>\n    <PackageReference Include=\"Nuke.Common\"{version} />\n  </ItemGroup>\n{body}</Project>\n";

    // ------------------------------------------------------------------ C#

    [Theory]
    [InlineData("outside")] // the repository
    [InlineData("repo/src/common")] // the build directory only
    public void A_Source_File_Behind_A_Directory_Link_Is_Not_Written(string where)
    {
        Write(where + "/Shared.cs", Shared);
        LinkDirectory("shared", Path.Combine([_temp, .. where.Split('/')]));

        var output = Migrate();

        Assert.Equal(Shared, Read(where + "/Shared.cs"));
        Assert.Contains("build/shared/Shared.cs is reached through a link and is outside the build directory, so it was not changed. It has code of NUKE's (lines 1, 2, 3)", output, StringComparison.Ordinal);
        Accounted("build/shared/Shared.cs", "boilerplate.outside-file");
        Assert.Contains("class Build : TampBuild", Read("repo/build/Build.cs"), StringComparison.Ordinal); // the build's own is migrated
        SecondRunChangesNothing();
    }

    /// <summary>The build is migrated by then and this file is not: a later run still says the same of it.</summary>
    [Fact]
    public void A_Later_Run_Names_The_Same_Lines()
    {
        Write("outside/Shared.cs", "using Nuke.Common;\nabstract class Shared : NukeBuild\n{\n    public bool Bad => IsFailing;\n}\n");
        LinkDirectory("shared", Outside);
        var first = Migrate();
        Assert.Contains("(lines 1, 2, 4)", first, StringComparison.Ordinal);
        Assert.Equal(first, Migrate());
    }

    [FileLinkFact]
    public void A_Source_File_That_Is_A_Link_Is_Not_Written()
    {
        Write("outside/Shared.cs", Shared);
        LinkFile("build/Shared.cs", "Shared.cs");

        var output = Migrate();

        Assert.Equal(Shared, Read("outside/Shared.cs"));
        Assert.Contains("build/Shared.cs is reached through a link", output, StringComparison.Ordinal);
        Accounted("build/Shared.cs", "boilerplate.outside-file");
        SecondRunChangesNothing();
    }

    /// <summary>A directory link, and in what it leads to another one.</summary>
    [Fact]
    public void A_Link_Behind_A_Link_Is_Followed()
    {
        Write("outside/Shared.cs", Shared);
        var middle = Path.Combine(Root, "build", "a");
        Directory.CreateDirectory(middle);
        _links.Add(DirectoryLink.Create(Path.Combine(middle, "b"), Outside));
        LinkDirectory("c", Path.Combine(middle, "b"));

        Migrate();

        Assert.Equal(Shared, Read("outside/Shared.cs"));
    }

    [Fact]
    public void A_Link_That_Stays_In_The_Build_Directory_Is_No_Obstacle()
    {
        Write("repo/build/real/Shared.cs", Shared);
        LinkDirectory("shared", Path.Combine(Root, "build", "real"));

        var output = Migrate();

        Assert.Contains("using Tamp;", Read("repo/build/real/Shared.cs"), StringComparison.Ordinal);
        Assert.DoesNotContain("through a link", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Build_Directory_That_Is_A_Link_Is_Migrated()
    {
        Write("elsewhere/build/Build.cs", Build);
        Write("elsewhere/build/_build.csproj", Project(" Version=\"9.0.4\""));
        _links.Add(DirectoryLink.Create(Path.Combine(Root, "ci"), Path.Combine(_temp, "elsewhere", "build")));

        Migrate("--build-dir", "ci");

        Assert.Contains("class Build : TampBuild", Read("elsewhere/build/Build.cs"), StringComparison.Ordinal);
    }

    /// <summary>The template <c>Configuration.cs</c> is deleted when it is the build's own.</summary>
    [Fact]
    public void A_Source_File_Outside_Is_Not_Deleted()
    {
        const string Configuration = "using Nuke.Common.Tooling;\nclass Configuration : Enumeration\n{\n    public static Configuration Debug = new Configuration { Value = nameof(Debug) };\n    public static implicit operator string(Configuration c) => c.Value;\n}\n";
        Write("outside/Configuration.cs", Configuration);
        LinkDirectory("shared", Outside);

        Migrate();

        Assert.Equal(Configuration, Read("outside/Configuration.cs"));
    }

    [Fact]
    public void A_Default_Target_Outside_Is_Said_On_Main()
    {
        const string Base = "using Nuke.Common;\nabstract class Base : NukeBuild\n{\n    public Target Pack => _ => _.Executes(() => { });\n}\n";
        Write("outside/Base.cs", Base);
        Write("repo/build/Build.cs", "using Nuke.Common;\nclass Build : Base\n{\n    public static int Main() => Execute<Build>(x => x.Pack);\n}\n");
        LinkDirectory("shared", Outside);

        Migrate();

        Assert.Equal(Base, Read("outside/Base.cs"));
        Assert.Contains("// TAMP-MIGRATE(boilerplate.entrypoint-default): Default target 'Pack' is declared in build/shared/Base.cs, which is outside the build directory", Read("repo/build/Build.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_File_Outside_With_Nothing_Of_Nukes_Is_Not_Mentioned()
    {
        Write("outside/Plain.cs", "static class Plain { }\n");
        LinkDirectory("shared", Outside);
        Assert.DoesNotContain("through a link", Migrate(), StringComparison.Ordinal);
        Assert.DoesNotContain("outside-file", Read("repo/build/_build.csproj"), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ project files

    [Fact]
    public void An_Imported_File_Behind_A_Directory_Link_Is_Not_Written()
    {
        Write("outside/usings.props", Usings);
        Write("repo/build/_build.csproj", Project(" Version=\"9.0.4\"", "  <Import Project=\"link/usings.props\" />\n"));
        LinkDirectory("link", Outside);

        var output = Migrate();

        Assert.Equal(Usings, Read("outside/usings.props"));
        Assert.Contains("build/link/usings.props is reached through a link", output, StringComparison.Ordinal);
        Accounted("build/link/usings.props", "boilerplate.usings");
        SecondRunChangesNothing();
    }

    [FileLinkFact]
    public void A_Directory_Build_File_That_Is_A_Link_Is_Not_Written()
    {
        Write("outside/Directory.Build.props", Usings);
        LinkFile("build/Directory.Build.props", "Directory.Build.props");

        var output = Migrate();

        Assert.Equal(Usings, Read("outside/Directory.Build.props"));
        Assert.Contains("build/Directory.Build.props is reached through a link", output, StringComparison.Ordinal);
        Accounted("build/Directory.Build.props", "boilerplate.usings");
        Assert.Contains("<Using Remove=\"Nuke.Common\" />", Read("repo/build/_build.csproj"), StringComparison.Ordinal); // as for one above the build
        SecondRunChangesNothing();
    }

    [FileLinkFact]
    public void A_Directory_Packages_File_That_Is_A_Link_Is_Not_Written()
    {
        const string Packages = "<Project>\n  <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>\n  <ItemGroup>\n    <PackageVersion Include=\"Nuke.Common\" Version=\"9.0.4\" />\n  </ItemGroup>\n</Project>\n";
        Write("outside/Directory.Packages.props", Packages);
        Write("repo/build/_build.csproj", Project(""));
        LinkFile("build/Directory.Packages.props", "Directory.Packages.props");

        var output = Migrate();

        Assert.Equal(Packages, Read("outside/Directory.Packages.props"));
        Assert.Contains("`build/Directory.Packages.props` still has a PackageVersion for Nuke.Common", output, StringComparison.Ordinal);
        Accounted("build/Directory.Packages.props", "boilerplate.build-project");
        Assert.Contains("<PackageVersion Include=\"Tamp.Core\"", Read("repo/build/_build.csproj"), StringComparison.Ordinal);
        SecondRunChangesNothing();
    }

    [FileLinkFact]
    public void A_Build_Project_That_Is_A_Link_Is_Not_Written()
    {
        var project = Read("repo/build/_build.csproj");
        Write("outside/Shared.csproj", project);
        File.Move(Path.Combine(Root, "build", "_build.csproj"), Path.Combine(_temp, "was.csproj"));
        LinkFile("build/_build.csproj", "Shared.csproj");
        Write("outside/more/Shared.cs", Shared);
        LinkDirectory("shared", Path.Combine(Outside, "more"));

        var output = Migrate();

        Assert.Equal(project, Read("outside/Shared.csproj"));
        Assert.Equal(Shared, Read("outside/more/Shared.cs"));
        Assert.Contains("build/_build.csproj is reached through a link", output, StringComparison.Ordinal);
        var report = Read("repo/tamp-migration.md");
        Assert.Contains("build/_build.csproj is reached through a link", report, StringComparison.Ordinal);
        Assert.Contains("`build/shared/Shared.cs` (through a link", report, StringComparison.Ordinal); // no project to have the marker
    }

    /// <summary>Beside the build directory only the bootstrap is written, and there it is the repository that counts.</summary>
    [Fact]
    public void A_Tool_Manifest_Outside_The_Repository_Is_Not_Written()
    {
        const string Manifest = "{ \"version\": 1, \"isRoot\": true, \"tools\": {} }\n";
        Write("repo/build.sh", "nuke\n");
        Write("outside/dotnet-tools.json", Manifest);
        _links.Add(DirectoryLink.Create(Path.Combine(Root, ".config"), Outside));

        var output = Migrate();

        Assert.Equal(Manifest, Read("outside/dotnet-tools.json"));
        Assert.Contains(".config/dotnet-tools.json is reached through a link and is outside the repository", output, StringComparison.Ordinal);
        Assert.Contains("Add dotnet-tamp", Read("repo/tamp-migration.md"), StringComparison.Ordinal);
    }

    /// <summary>What decides is the write itself: should the migration ever plan one for a file outside, none is made.</summary>
    [Fact]
    public void No_Write_And_No_Delete_Leaves_The_Build_Directory()
    {
        Write("outside/Shared.cs", Shared);
        LinkDirectory("shared", Outside);
        const string Linked = "build/shared/Shared.cs";
        SourceFile own = new("build/Build.cs", "changed"), linked = new(Linked, "changed");
        MigrationResult[] planned =
        [
            new([own, linked], [], Changes("build/Build.cs", Linked)),
            new([own], [], Changes("build/Build.cs")) { Deleted = [Linked] },
            new([own], [new GeneratedFile("build/shared/New.cs", "new", Created: true)], Changes("build/Build.cs")),
        ];
        foreach (var result in planned)
        {
            var written = new List<string>();
            Assert.Contains("is reached through a link and is not in the build directory, so nothing was written", Program.Rewrite(Root, "build", result, written), StringComparison.Ordinal);
            Assert.Empty(written);
        }
        Assert.Equal(Shared, Read("outside/Shared.cs"));
        Assert.Equal(Build, Read("repo/build/Build.cs"));
        Assert.False(File.Exists(Path.Combine(Outside, "New.cs")));

        static MigrationReport Changes(params string[] files) => new() { MappingVersion = "1", Files = [], ChangedFiles = files, Sites = [] };
    }

    // ------------------------------------------------------------------ helpers

    private void LinkDirectory(string name, string target) => _links.Add(DirectoryLink.Create(Path.Combine(Root, "build", name), target));

    private void LinkFile(string link, string target) => File.CreateSymbolicLink(Path.Combine([Root, .. link.Split('/')]), Path.Combine(Outside, target));

    // The warnings that the run prints. (Not read off the console: that is one for all the tests that run at the same time.)
    private string Migrate(params string[] more)
    {
        var warnings = new List<string>();
        Assert.Equal(0, Program.Run(["nuke", "--root", Root, "--allow-dirty", "--tamp-version", "1.21.2", .. more], new NoCompiler(), warned: warnings.Add));
        return string.Join('\n', warnings);
    }

    // The marker is in the build project, and both reports have it.
    private void Accounted(string file, string rule)
    {
        Assert.Contains($"TAMP-MIGRATE({rule}): ", Read("repo/build/_build.csproj"), StringComparison.Ordinal);
        Assert.Contains($"`{file}`", Read("repo/build/_build.csproj"), StringComparison.Ordinal);
        Assert.Contains(file, Read("repo/tamp-migration.md"), StringComparison.Ordinal);
        using var report = JsonDocument.Parse(Read("repo/tamp-migration.json"));
        Assert.Contains(report.RootElement.GetProperty("sites").EnumerateArray(),
            s => s.GetProperty("ruleId").GetString() == rule && s.TryGetProperty("marker", out var marker) && marker.GetString()!.Contains($"`{file}`", StringComparison.Ordinal));
        Assert.DoesNotContain(report.RootElement.GetProperty("changedFiles").EnumerateArray(), f => f.GetString() == file);
    }

    private void SecondRunChangesNothing()
    {
        var before = Files();
        Migrate();
        Assert.Equal(before, Files());

        Dictionary<string, string> Files() => Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetFileName(f).StartsWith("tamp-migration.", StringComparison.Ordinal)).ToDictionary(f => f, File.ReadAllText);
    }

    private string Read(string path) => File.ReadAllText(Path.Combine([_temp, .. path.Split('/')]));

    private void Write(string path, string text)
    {
        var full = Path.Combine([_temp, .. path.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private sealed class NoCompiler : IBuildCompiler
    {
        public CompileResult Compile(string project, TimeSpan timeout) => throw new InvalidOperationException("nothing is verified here");
        public BuildStart Start(string root, string projectPath, TimeSpan timeout) => throw new InvalidOperationException("nor started");
    }
}
