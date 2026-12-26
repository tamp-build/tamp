using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Tamp.Migrate.Report;
using Tamp.Migrate.Verify;
using Tamp.Tests;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>What the migration leaves on disk, in bytes, and what its options print (tamp-build/tamp#311, #332).</summary>
public sealed class MigrateFilesTests : IDisposable
{
    private const string Build = "using System;\nusing Nuke.Common;\n\nclass Build : NukeBuild\n{\n    public static int Main() => Execute<Build>(x => x.Pack);\n    // caf|\n    public Target Pack => _ => _.Executes(() => { });\n    string N => /* | | */ EnvironmentInfo.IsWin + \"\";\n}\n";

    private readonly string _root = PhysicalPath.Of(Directory.CreateTempSubdirectory("tamp-migrate-files-").FullName);

    public MigrateFilesTests()
    {
        Directory.CreateDirectory(In("build"));
        Write("build/Build.cs", Encoding.UTF8.GetBytes(Build));
        Write("build/_build.csproj", Encoding.UTF8.GetBytes(Project()));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the OS temp directory */ }
    }

    private static string Project(string properties = "    <TargetFramework>net10.0</TargetFramework>\n", string more = "") =>
        $"<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n{properties}  </PropertyGroup>\n{more}  <ItemGroup>\n    <PackageReference Include=\"Nuke.Common\" Version=\"9.0.4\" />\n  </ItemGroup>\n</Project>\n";

    // ------------------------------------------------------------------ --help, --version

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("nuke", "--help")]
    [InlineData("nuke", "-h")]
    [InlineData("nuke", "--dry-run", "--help")]
    public void Help_Is_Printed_On_Stdout(params string[] arguments)
    {
        var (run, report) = Tool(arguments);
        Assert.True(run is { ExitCode: 0, StandardError: "" } && run.StandardOutput.Contains("tamp migrate nuke", StringComparison.Ordinal) && run.StandardOutput.Contains("--help, -h", StringComparison.Ordinal), report.ToString());
        Unchanged();
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("nuke", "--version")]
    public void The_Version_Is_Printed_On_Stdout(params string[] arguments)
    {
        var (run, report) = Tool(arguments);
        Assert.True(run is { ExitCode: 0, StandardError: "" } && run.StandardOutput.StartsWith("tamp-migrate ", StringComparison.Ordinal) && run.StandardOutput.Trim().Split('\n').Length == 1, report.ToString());
        Unchanged();
    }

    private (DotnetBuildCompiler.Finished Run, RunReport Report) Tool(string[] arguments)
    {
        var report = new RunReport();
        return (report.Run("dotnet", [ForChildProcesses.File("Tamp.Migrate"), .. arguments], _root, TimeSpan.FromMinutes(5)), report);
    }

    private void Unchanged()
    {
        Assert.Equal(Build, Encoding.UTF8.GetString(Bytes("build/Build.cs")));
        Assert.False(File.Exists(In("tamp-migration.md")));
    }

    // ------------------------------------------------------------------ [Solution]

    // A solution between the build and the root makes that folder Tamp's root directory (#377).
    [Fact]
    public void The_Solutions_Path_Is_Not_Written_In_Below_Another_Root()
    {
        const string source = "using Nuke.Common;\nusing Nuke.Common.ProjectModel;\n\nclass Build : NukeBuild\n{\n    public static int Main() => Execute<Build>();\n    [Solution] readonly Solution Solution;\n}\n";
        foreach (var folder in new[] { "tools/build", "other/build", ".nuke" }) Directory.CreateDirectory(In(folder));
        foreach (var name in new[] { "tools/build/Build.cs", "other/build/Build.cs" }) Write(name, Encoding.UTF8.GetBytes(source));
        foreach (var name in new[] { "App.sln", "tools/Tools.sln" }) Write(name, []);
        Write(".nuke/parameters.json", "{ \"Solution\": \"App.sln\" }"u8.ToArray());

        foreach (var (directory, attribute) in new[] { ("tools/build", "[Solution]"), ("other/build", "[Solution(\"App.sln\")]") })
        {
            var (run, report) = Tool(["nuke", "--allow-dirty", "--build-dir", directory]);
            var text = Encoding.UTF8.GetString(Bytes($"{directory}/Build.cs"));
            Assert.True(run.ExitCode == 0 && text.Contains($"    {attribute} readonly Solution Solution;", StringComparison.Ordinal), report.ToString());
            Assert.Equal(attribute == "[Solution]", text.Contains("move tools/Tools.sln beside .nuke", StringComparison.Ordinal));
        }
    }

    // What marks Tamp's root directory can be above the folder that is migrated (#382).
    [Fact]
    public void A_Root_Above_The_Migrated_Folder_Is_Seen()
    {
        foreach (var folder in new[] { "tools/x/build", "tools/x/.nuke", ".git" }) Directory.CreateDirectory(In(folder));
        Write("tools/x/build/Build.cs", Encoding.UTF8.GetBytes(Build));
        var (run, report) = Tool(["nuke", "--allow-dirty", "--root", In("tools/x")]);
        Assert.True(run.ExitCode == 0 && Encoding.UTF8.GetString(Bytes("tools/x/build/Build.cs")).Contains("Here that is ../.. (seen from the folder that was migrated), because of .git.", StringComparison.Ordinal), report.ToString());
    }

    // The workflows that start the build can set NUKE's root (#383).
    [Fact]
    public void A_Root_That_A_Workflow_Sets_Is_Seen()
    {
        foreach (var folder in new[] { "build", ".nuke", ".git", ".github/workflows" }) Directory.CreateDirectory(In(folder));
        Write("build/Build.cs", Encoding.UTF8.GetBytes(Build));
        Write(".github/workflows/ci.yml", "env:\n  NUKE_ROOT: src\n"u8.ToArray());
        var (run, report) = Tool(["nuke", "--allow-dirty", "--root", In("")]);
        Assert.True(run.ExitCode == 0 && Encoding.UTF8.GetString(Bytes("build/Build.cs")).Contains(".github/workflows/ci.yml (line 2) has NUKE_ROOT: src.", StringComparison.Ordinal), report.ToString());
    }

    // ------------------------------------------------------------------ RollForward

    private const string Rolls = "    <!-- Run on a newer .NET where .NET 10 is not installed. -->\n    <RollForward>Major</RollForward>\n";

    [Theory]
    [InlineData("    <TargetFramework>net10.0</TargetFramework>\n    <NoWarn>CS0649</NoWarn>\n")]
    [InlineData("    <TargetFramework>net8.0</TargetFramework>\n    <NoWarn>CS0649</NoWarn>\n")] // becomes net10.0
    public void A_Build_For_Net10_Rolls_Forward(string properties)
    {
        var project = MigratedProject(Project(properties));
        Assert.Contains("    <TargetFramework>net10.0</TargetFramework>\n" + Rolls + "    <NoWarn>", project, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("    <TargetFramework>net10.0</TargetFramework>\n    <RollForward>LatestMinor</RollForward>\n")]
    [InlineData("    <TargetFramework>net10.0</TargetFramework>\n    <RollForward Condition=\"'$(CI)' == ''\">Major</RollForward>\n")]
    [InlineData("    <TargetFramework>net11.0</TargetFramework>\n")]
    public void A_Build_That_Says_So_Itself_Or_Is_For_A_Newer_Net_Is_Left(string properties)
    {
        var project = MigratedProject(Project(properties));
        Assert.Contains(properties, project, StringComparison.Ordinal);
        Assert.DoesNotContain(Rolls, project, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<TargetFramework>net10.0</TargetFramework>", true)]
    [InlineData("<TargetFramework>net11.0</TargetFramework>", false)]
    [InlineData("<TargetFramework>net10.0</TargetFramework><RollForward>Disable</RollForward>", false)]
    public void A_Framework_From_Directory_Build_Props_Counts(string shared, bool rolls)
    {
        var props = $"<Project>\n  <PropertyGroup>{shared}</PropertyGroup>\n</Project>\n";
        Write("Directory.Build.props", Encoding.UTF8.GetBytes(props));

        var project = MigratedProject(Project(""));

        Assert.Equal(rolls, project.Contains("    <OutputType>Exe</OutputType>\n" + Rolls + "  </PropertyGroup>", StringComparison.Ordinal));
        Assert.Equal(rolls, project.Contains("RollForward", StringComparison.Ordinal));
        Assert.Equal(props, Encoding.UTF8.GetString(Bytes("Directory.Build.props")));
    }

    /// <summary>With a framework that has a condition, the property still goes where there is none.</summary>
    [Fact]
    public void RollForward_Has_No_Condition()
    {
        var project = MigratedProject(Project("    <TargetFramework Condition=\"'$(X)' == ''\">net10.0</TargetFramework>\n", "  <PropertyGroup Condition=\"'$(X)' != ''\">\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n"));
        var property = Assert.Single(XDocument.Parse(project).Descendants("RollForward"));
        Assert.Null(property.Parent!.Attribute("Condition"));
    }

    [Fact]
    public void In_A_Project_On_One_Line_With_A_Namespace_It_Is_In_Both()
    {
        const string Ns = "http://schemas.microsoft.com/developer/msbuild/2003";
        var project = MigratedProject($"<Project Sdk=\"Microsoft.NET.Sdk\" xmlns=\"{Ns}\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"Nuke.Common\" Version=\"9.0.4\" /></ItemGroup></Project>\n");
        Assert.Contains("<PropertyGroup><TargetFramework>net10.0</TargetFramework><RollForward>Major</RollForward></PropertyGroup>", project, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the framework

    [Theory]
    [InlineData("<TargetFrameworks>net10.0</TargetFrameworks>", "<TargetFrameworks>net10.0</TargetFrameworks>", true)]
    [InlineData("<TargetFrameworks>net11.0</TargetFrameworks>", "<TargetFrameworks>net11.0</TargetFrameworks>", false)]
    [InlineData("<TargetFrameworks>net10.0; net11.0</TargetFrameworks>", "<TargetFrameworks>net10.0; net11.0</TargetFrameworks>", true)]
    [InlineData("<TargetFrameworks>net8.0;net11.0</TargetFrameworks>", "<TargetFrameworks>net10.0;net11.0</TargetFrameworks>", true)]
    [InlineData("<TargetFrameworks>net9.0;$(More)</TargetFrameworks>", "<TargetFrameworks>net10.0;$(More)</TargetFrameworks>", true)]
    [InlineData("<TargetFrameworks>net8.0;net10.0</TargetFrameworks>", "<TargetFramework>net10.0</TargetFramework>", true)] // --verify and `dotnet run` take one said this way
    public void Of_Several_Frameworks_Those_Tamp_Has_No_Build_For_Are_Replaced(string before, string after, bool rolls) =>
        Assert.Contains($"    {after}\n{(rolls ? Rolls : "")}  </PropertyGroup>", MigratedProject(Project($"    {before}\n")), StringComparison.Ordinal);

    [Theory]
    [InlineData("<TargetFramework>net8.0</TargetFramework>", "<TargetFramework>net10.0</TargetFramework>")]
    [InlineData("<TargetFrameworks>net8.0;net9.0</TargetFrameworks>", "<TargetFrameworks>net10.0</TargetFrameworks>")]
    [InlineData("<TargetFramework>net10.0</TargetFramework>", null)]
    [InlineData("<Of>net8.0</Of><TargetFramework>$(Of)</TargetFramework>", null)] // not known here
    public void An_Old_Framework_From_Directory_Build_Props_Is_Replaced_In_The_Project(string shared, string? own)
    {
        var props = Encoding.UTF8.GetBytes($"<Project>\n  <PropertyGroup>{shared}</PropertyGroup>\n</Project>\n");
        Write("Directory.Build.props", props);

        var project = MigratedProject(Project(""));

        Assert.Equal(own is not null, project.Contains("TargetFramework", StringComparison.Ordinal));
        if (own is not null) Assert.Contains($"    <OutputType>Exe</OutputType>\n    {own}\n{Rolls}  </PropertyGroup>", project, StringComparison.Ordinal);
        Assert.Equal(props, Bytes("Directory.Build.props"));
    }

    // ------------------------------------------------------------------ MSBuild's old namespace

    private const string Old = "xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"";

    [Theory]
    [InlineData("")]
    [InlineData("  <ItemGroup xmlns=\"\">\n    <PackageReference Include=\"Tamp.Core\" Version=\"1.21.2\" />\n  </ItemGroup>\n")] // what an earlier version made of it
    public void A_Project_In_MSBuilds_Namespace_Is_Migrated_Like_Another(string more)
    {
        var plain = Project();
        var expected = MigratedProject(plain).Replace("<Project Sdk=\"Microsoft.NET.Sdk\">", $"<Project Sdk=\"Microsoft.NET.Sdk\" {Old}>", StringComparison.Ordinal);
        Write("build/Build.cs", Encoding.UTF8.GetBytes(Build));

        var project = MigratedProject(plain.Replace("<Project Sdk=\"Microsoft.NET.Sdk\">", $"<Project Sdk=\"Microsoft.NET.Sdk\" {Old}>", StringComparison.Ordinal).Replace("</Project>", more + "</Project>", StringComparison.Ordinal));

        Assert.DoesNotContain("xmlns=\"\"", project, StringComparison.Ordinal);
        Assert.DoesNotContain("Nuke.Common", project, StringComparison.Ordinal);
        if (more.Length == 0) Assert.Equal(expected, project);
    }

    [Fact]
    public void So_Are_Its_Package_Versions_And_Usings()
    {
        Write("build/Directory.Packages.props", Encoding.UTF8.GetBytes($"<Project {Old}>\n  <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>\n  <ItemGroup>\n    <PackageVersion Include=\"Nuke.Common\" Version=\"9.0.4\" />\n  </ItemGroup>\n</Project>\n"));
        Write("build/Directory.Build.props", Encoding.UTF8.GetBytes($"<Project {Old}>\n  <ItemGroup>\n    <Using Include=\"Nuke.Common\" />\n  </ItemGroup>\n</Project>\n"));
        var project = MigratedProject(Project().Replace("<Project Sdk=\"Microsoft.NET.Sdk\">", $"<Project Sdk=\"Microsoft.NET.Sdk\" {Old}>", StringComparison.Ordinal).Replace(" Version=\"9.0.4\"", "", StringComparison.Ordinal));
        Assert.Contains("    <PackageReference Include=\"Tamp.Core\" />\n", project, StringComparison.Ordinal);
        Assert.Contains("    <PackageVersion Include=\"Tamp.Core\" Version=\"1.21.2\" />\n", Encoding.UTF8.GetString(Bytes("build/Directory.Packages.props")), StringComparison.Ordinal);
        Assert.Contains("    <Using Include=\"Tamp\" />\n", Encoding.UTF8.GetString(Bytes("build/Directory.Build.props")), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ a file that can't be written

    [Theory]
    [InlineData("build/Build.cs")]
    [InlineData("build/_build.csproj")] // written after the C# files
    public void A_Read_Only_File_Stops_The_Run_Before_Anything_Is_Changed(string path)
    {
        Write("build/Another.cs", Encoding.UTF8.GetBytes("using Nuke.Common;\nclass Another : NukeBuild { }\n"));
        string[] all = ["build/Another.cs", "build/Build.cs", "build/_build.csproj"];
        var before = all.Select(Bytes).ToList();
        var there = Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
        FileStream? held = null;
        try
        {
            // Read-only stops an open for writing on every OS (the CI user is not root); held as well, for one who is.
            held = new FileStream(In(path), FileMode.Open, FileAccess.Read, FileShare.Read);
            File.SetAttributes(In(path), FileAttributes.ReadOnly);
            Assert.Equal(MigrateExitCodes.Report, Program.Run(["nuke", "--root", _root, "--allow-dirty", "--tamp-version", "1.21.2"], new OneError(() => throw new InvalidOperationException("nothing is verified here"))));
        }
        finally
        {
            held?.Dispose();
            File.SetAttributes(In(path), FileAttributes.Normal);
        }
        Assert.Equal(before, all.Select(Bytes));
        Assert.Equal(there, Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));

        Migrate(); // and with that cleared, it goes through
        Assert.Contains("class Build : TampBuild", Raw(Bytes("build/Build.cs")), StringComparison.Ordinal);
    }

    /// <summary>Migrated by an earlier version, or the line taken out since: another run changes nothing.</summary>
    [Fact]
    public void A_Migrated_Build_Does_Not_Get_It_Later()
    {
        var without = MigratedProject(Project()).Replace(Rolls, "", StringComparison.Ordinal);
        Write("build/_build.csproj", Encoding.UTF8.GetBytes(without));
        Migrate();
        Assert.Equal(without, Encoding.UTF8.GetString(Bytes("build/_build.csproj")));
    }

    private string MigratedProject(string project)
    {
        Write("build/_build.csproj", Encoding.UTF8.GetBytes(project));
        Migrate();
        var first = Bytes("build/_build.csproj");
        Migrate();
        Assert.Equal(first, Bytes("build/_build.csproj"));
        return Encoding.UTF8.GetString(first);
    }

    // ------------------------------------------------------------------ bytes

    [Theory]
    [InlineData(false, new byte[] { 0x41 })]
    [InlineData(true, new byte[] { 0x41 })]
    [InlineData(false, new byte[] { 0x3D, 0xD8 })] // half a pair: it and the comment around it stay
    [InlineData(true, new byte[] { 0xD8, 0x3D, 0x41 })]
    public void Utf16_Keeps_What_Is_No_Character(bool bigEndian, byte[] stray)
    {
        var encoding = new UnicodeEncoding(bigEndian, byteOrderMark: true);
        Write("build/Build.cs", [.. encoding.Preamble, .. encoding.GetBytes(Build + "// "), .. stray]);
        Migrate();
        var bytes = Bytes("build/Build.cs");
        Assert.Equal(encoding.Preamble, bytes[..2]);
        Assert.Contains("class Build : TampBuild", encoding.GetString(bytes[2..]), StringComparison.Ordinal);
        Assert.Equal([.. encoding.GetBytes("// "), .. stray], bytes[^(6 + stray.Length)..]);
        SecondRunChangesNothing();
    }

    // Latin-1 characters, a character cut off, a surrogate, and bytes that are never in UTF-8; `|` in the text is where they go.
    private static readonly byte[][] Invalid = [[0xE9], [0xF0, 0x9F, 0x98], [0xED, 0xA0, 0x80, 0xFF, 0xC0]];

    private static byte[] Marked(string text)
    {
        var parts = text.Split('|');
        return [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(parts[0]), .. parts.Skip(1).SelectMany((p, i) => Invalid[i % Invalid.Length].Concat(Encoding.UTF8.GetBytes(p)))];
    }

    // One byte to a character, so nothing is lost in the comparison.
    private static string Raw(byte[] bytes) => Encoding.Latin1.GetString(bytes);

    [Fact]
    public void Bytes_That_Are_Not_Utf8_Stay_In_A_File_With_Its_Mark()
    {
        // With a character that is for private use, so that the ones that stand for the bytes have to be others.
        var source = Build.Replace("caf|", "caf| \uF8FF \u20AC \U0001F600", StringComparison.Ordinal);
        var project = Project().Replace("  <ItemGroup>", "  <!-- caf| | -->\n  <ItemGroup>", StringComparison.Ordinal);
        Write("build/Build.cs", Marked(source));
        Write("build/_build.csproj", Marked(project));

        Migrate();

        var output = Raw(Bytes("build/Build.cs"));
        Assert.StartsWith("\u00EF\u00BB\u00BFusing System;\nusing Tamp;\n", output, StringComparison.Ordinal);
        foreach (var line in new[] { 6, 8 }) Assert.Contains(Raw(Marked(source)).Split('\n')[line] + "\n", output, StringComparison.Ordinal);
        Assert.Contains("\n  <!-- caf\u00E9 \u00F0\u009F\u0098 -->\n", Raw(Bytes("build/_build.csproj")), StringComparison.Ordinal);
        Assert.Contains("Tamp.Core", Raw(Bytes("build/_build.csproj")), StringComparison.Ordinal);
        SecondRunChangesNothing();
    }

    /// <summary>Every byte that can be wrong, on its own and twice, comes back; the compiler's view has U+FFFD for them.</summary>
    [Fact]
    public void Any_Byte_Comes_Back()
    {
        byte[] all = [0xEF, 0xBB, 0xBF, .. Enumerable.Range(0x80, 0x80).SelectMany(b => new byte[] { (byte)'a', (byte)b, (byte)b, (byte)'\n' })];
        Write("x.txt", all);
        var text = TextFile.Read(In("x.txt"));
        Assert.Equal(all.Length - 3, text.Length);
        TextFile.Replace(In("x.txt"), "//" + text);
        Assert.Equal((byte[])[0xEF, 0xBB, 0xBF, (byte)'/', (byte)'/', .. all[3..]], Bytes("x.txt"));
        Assert.Equal(Encoding.UTF8.GetString(all.AsSpan(3)), TextFile.ReadAsCompiled(In("x.txt"))[2..]);
    }

    /// <summary>The compiler counts one character for a cut-off one of three bytes. An error after it on the line has to be found under its marker.</summary>
    [Fact]
    public void Verify_Finds_The_Place_The_Compiler_Reports_After_Such_Bytes()
    {
        Write("build/Build.cs", Marked(Build.Replace("/* | | */", "/* | | */ Nope +", StringComparison.Ordinal)));

        var exit = Program.Run(["nuke", "--root", _root, "--allow-dirty", "--tamp-version", "1.21.2", "--verify"], new OneError(() =>
        {
            var lines = File.ReadAllText(In("build/Build.cs")).Split('\n');
            var line = Array.FindIndex(lines, l => l.Contains("EnvironmentInfo", StringComparison.Ordinal) && !l.Contains("TAMP-MIGRATE", StringComparison.Ordinal));
            var column = lines[line].IndexOf("EnvironmentInfo", StringComparison.Ordinal) + 1;
            return new CompilerError(In("build/Build.cs"), line + 1, column, line + 1, column + "EnvironmentInfo".Length, "CS0103", "The name 'EnvironmentInfo' does not exist in the current context");
        }));

        Assert.Equal(MigrateExitCodes.Success, exit);
        var verify = VerifyReport.Read(File.ReadAllText(In("tamp-migration.json")))!;
        Assert.Equal((VerifyStatus.Flagged, 1), (verify.Status, verify.Errors));
    }

    private sealed class OneError(Func<CompilerError> error) : IBuildCompiler
    {
        public CompileResult Compile(string project, TimeSpan timeout) => new() { Succeeded = false, Errors = [error()] };
        public BuildStart Start(string root, string projectPath, TimeSpan timeout) => throw new InvalidOperationException("it has an error");
    }

    // ------------------------------------------------------------------ CR

    [Fact]
    public void A_File_With_Cr_Only_Gets_No_Other_Line_End()
    {
        const string Usings = "<Project>\n  <ItemGroup>\n    <Using Include=\"System\" />\n    <Using Include=\"Nuke.Common\" />\n    <Using Include=\"Nuke.Common.IO\" />\n    <Using Include=\"System.Linq\" />\n  </ItemGroup>\n</Project>\n";
        Write("build/Build.cs", Cr(Build));
        Write("build/_build.csproj", Cr(Project()));
        Write("build/Directory.Build.props", Cr(Usings));
        Migrate();
        string[] files = ["build/Build.cs", "build/_build.csproj", "build/Directory.Build.props"];
        var migrated = files.Select(f => Raw(Bytes(f))).ToList();
        Assert.All(migrated, t => Assert.DoesNotContain('\n', t));
        Assert.Contains("\r    // TAMP-MIGRATE(boilerplate.unmapped-name): ", migrated[0], StringComparison.Ordinal);
        Assert.Contains("\r    <RollForward>Major</RollForward>\r", migrated[1], StringComparison.Ordinal);

        // The same as with the usual line end, apart from it: also where a line is taken out.
        Write("build/Build.cs", Encoding.UTF8.GetBytes(Build));
        Write("build/_build.csproj", Encoding.UTF8.GetBytes(Project()));
        Write("build/Directory.Build.props", Encoding.UTF8.GetBytes(Usings));
        Migrate();
        Assert.Equal(files.Select(f => Raw(Bytes(f))), migrated.Select(t => t.Replace('\r', '\n')));

        static byte[] Cr(string text) => Encoding.UTF8.GetBytes(text.Replace('\n', '\r'));
    }

    [Fact]
    public void The_Report_Has_The_Line_Of_A_Marker_In_A_File_With_Cr_Only()
    {
        Write("build/Build.cs", Encoding.UTF8.GetBytes(Build.Replace('\n', '\r')));
        Migrate();
        Migrate(); // the marker is one the file had already
        var at = Array.FindIndex(Raw(Bytes("build/Build.cs")).Split('\r'), l => l.Contains("TAMP-MIGRATE(boilerplate.unmapped-name)", StringComparison.Ordinal)) + 1;
        using var report = JsonDocument.Parse(File.ReadAllText(In("tamp-migration.json")));
        var site = Assert.Single(report.RootElement.GetProperty("carriedMarkers").EnumerateArray(), s => s.GetProperty("ruleId").GetString() == "boilerplate.unmapped-name");
        Assert.Equal(at, site.GetProperty("line").GetInt32());
    }

    // ------------------------------------------------------------------ links that lead nowhere

    [Theory]
    [InlineData("build/shared")]
    [InlineData("build/a/shared")]
    [InlineData("build/shared.cs")]
    public void A_Directory_Link_That_Leads_Nowhere_Is_Named_And_The_Rest_Is_Migrated(string link)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(In(link))!);
        DirectoryLink.Create(In(link), Path.Combine(_root, "gone"));
        NamedAndMigrated(link);
    }

    [Fact]
    public void Links_That_Lead_To_Each_Other_Are_Named()
    {
        DirectoryLink.Create(In("build/one"), In("build/two"));
        DirectoryLink.Create(In("build/two"), In("build/one"));
        NamedAndMigrated("build/one", "build/two");
    }

    [FileLinkFact]
    public void A_File_Link_That_Leads_Nowhere_Is_Named()
    {
        string[] links = ["build/Directory.Build.props", "build/Shared.cs"];
        foreach (var link in links) File.CreateSymbolicLink(In(link), Path.Combine(_root, "gone", "Shared.cs"));
        NamedAndMigrated(links);
    }

    /// <summary>The hash says what the build was made of: with such a link, too, and another one when it leads somewhere again.</summary>
    [Fact]
    public void A_Link_That_Leads_Nowhere_Is_Part_Of_The_Inputs()
    {
        var before = BuildInputs.Hash(_root, "build");
        DirectoryLink.Create(In("build/shared"), Path.Combine(_root, "gone"));
        var with = BuildInputs.Hash(_root, "build");
        Assert.NotNull(with);
        Assert.NotEqual(before, with);
        Directory.CreateDirectory(In("gone"));
        Write("gone/Shared.cs", "class Shared { }"u8.ToArray());
        Assert.NotEqual(with, BuildInputs.Hash(_root, "build"));
    }

    private void NamedAndMigrated(params string[] links)
    {
        var warnings = Migrate();
        Assert.Equal(links, warnings.Where(w => w.Contains(" is a link that leads nowhere", StringComparison.Ordinal)).Select(w => w.Split(' ')[0]));
        Assert.Contains("class Build : TampBuild", Raw(Bytes("build/Build.cs")), StringComparison.Ordinal);
        Assert.Contains("Tamp.Core", Raw(Bytes("build/_build.csproj")), StringComparison.Ordinal);
        using (var report = JsonDocument.Parse(File.ReadAllText(In("tamp-migration.json"))))
            Assert.Equal(links, report.RootElement.GetProperty("sites").EnumerateArray().Where(s => s.GetProperty("ruleId").GetString() == "boilerplate.outside-file").Select(s => s.GetProperty("file").GetString()));
        SecondRunChangesNothing();
    }

    // ------------------------------------------------------------------ helpers

    private string In(string path) => Path.Combine([_root, .. path.Split('/')]);
    private byte[] Bytes(string path) => File.ReadAllBytes(In(path));
    private void Write(string path, byte[] bytes) => File.WriteAllBytes(In(path), bytes);

    private List<string> Migrate()
    {
        var warnings = new List<string>();
        Assert.Equal(MigrateExitCodes.Success, Program.Run(["nuke", "--root", _root, "--allow-dirty", "--tamp-version", "1.21.2"], new OneError(() => throw new InvalidOperationException("nothing is verified here")), warned: warnings.Add));
        return warnings;
    }

    private void SecondRunChangesNothing()
    {
        string[] files = ["build/Build.cs", "build/_build.csproj"];
        var before = files.Select(Bytes).ToList();
        Migrate();
        Assert.Equal(before, files.Select(Bytes));
    }
}
