using Xunit;

namespace Tamp.Core.Tests;

public sealed class SolutionTests : IDisposable
{
    private readonly string _scratch;

    public SolutionTests()
    {
        _scratch = Path.Combine(Path.GetTempPath(), "tamp-sln-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratch);
    }

    public void Dispose()
    {
        try { Directory.Delete(_scratch, recursive: true); } catch { }
    }

    private AbsolutePath Write(string relative, string content)
    {
        var p = Path.Combine(_scratch, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        return AbsolutePath.Create(p);
    }

    private AbsolutePath ScratchRoot() => AbsolutePath.Create(_scratch);

    // ---- [Solution] attribute discovery (TAM-108, TAM-109) ----

    [Fact]
    public void Attribute_Positional_Ctor_Sets_Path()
    {
        var attr = new SolutionAttribute("src/dotnet/Foo.slnx");
        Assert.Equal("src/dotnet/Foo.slnx", attr.Path);
    }

    [Fact]
    public void Attribute_Positional_Ctor_Rejects_Empty()
    {
        Assert.Throws<ArgumentException>(() => new SolutionAttribute(""));
        Assert.Throws<ArgumentException>(() => new SolutionAttribute("   "));
    }

    [Fact]
    public void Attribute_Explicit_Path_Wins_Over_Discovery()
    {
        Write("Foo.slnx", "<Solution />");                 // top-level decoy
        Write("nested/Bar.slnx", "<Solution />");         // target
        var attr = new SolutionAttribute("nested/Bar.slnx");
        var located = attr.LocateSolutionFor(ScratchRoot());
        Assert.EndsWith("Bar.slnx", located.Value);
    }

    [Fact]
    public void Attribute_Explicit_Missing_Path_Throws_With_Helpful_Message()
    {
        var attr = new SolutionAttribute("does-not-exist.slnx");
        var ex = Assert.Throws<InvalidOperationException>(() => attr.LocateSolutionFor(ScratchRoot()));
        Assert.Contains("does-not-exist.slnx", ex.Message);
        Assert.Contains("file does not exist", ex.Message);
    }

    [Fact]
    public void Attribute_Discovers_Solution_At_Root()
    {
        Write("Foo.slnx", "<Solution />");
        var attr = new SolutionAttribute();
        var located = attr.LocateSolutionFor(ScratchRoot());
        Assert.EndsWith("Foo.slnx", located.Value);
    }

    [Fact]
    public void Attribute_Discovers_Single_Solution_In_Subtree()
    {
        // TAM-108 — monorepo with one solution under src/dotnet/.
        Write("src/dotnet/HoldFast.Backend.slnx", "<Solution />");
        var attr = new SolutionAttribute();
        var located = attr.LocateSolutionFor(ScratchRoot());
        Assert.EndsWith("HoldFast.Backend.slnx", located.Value);
    }

    [Fact]
    public void Attribute_Skips_node_modules_bin_obj_During_Subtree_Search()
    {
        // Performance / correctness: don't descend into the noise. A solution buried in
        // node_modules/ would NOT match — the consumer can still set Path explicitly.
        Write("node_modules/some-package/Buried.slnx", "<Solution />");
        Write("bin/Release/Buried.slnx", "<Solution />");
        Write("src/Real.slnx", "<Solution />");
        var attr = new SolutionAttribute();
        var located = attr.LocateSolutionFor(ScratchRoot());
        Assert.EndsWith("Real.slnx", located.Value);
    }

    [Fact]
    public void Attribute_Ambiguous_Subtree_Match_Throws_With_Candidates()
    {
        Write("src/A.slnx", "<Solution />");
        Write("other/B.slnx", "<Solution />");
        var attr = new SolutionAttribute();
        var ex = Assert.Throws<InvalidOperationException>(() => attr.LocateSolutionFor(ScratchRoot()));
        Assert.Contains("multiple solution files", ex.Message);
        Assert.Contains("A.slnx", ex.Message);
        Assert.Contains("B.slnx", ex.Message);
        Assert.Contains("[Solution(\"", ex.Message);  // points at positional ctor in fix-it hint
    }

    [Fact]
    public void Attribute_No_Solution_Anywhere_Throws_With_Install_Hint()
    {
        var attr = new SolutionAttribute();
        var ex = Assert.Throws<InvalidOperationException>(() => attr.LocateSolutionFor(ScratchRoot()));
        Assert.Contains("could not locate any .slnx", ex.Message);
    }

    [Fact]
    public void Attribute_Top_Level_Wins_Over_Subtree()
    {
        Write("Foo.slnx", "<Solution />");
        Write("src/dotnet/Bar.slnx", "<Solution />");
        var attr = new SolutionAttribute();
        var located = attr.LocateSolutionFor(ScratchRoot());
        Assert.EndsWith("Foo.slnx", located.Value);
    }

    [Fact]
    public void Attribute_Mixed_slnx_And_sln_In_Subtree_Both_Counted()
    {
        Write("src/dotnet/Foo.sln", "Project");
        var attr = new SolutionAttribute();
        var located = attr.LocateSolutionFor(ScratchRoot());
        Assert.EndsWith("Foo.sln", located.Value);
    }

    // ---- the same choice on every machine (#385) ----

    /// <summary>However the file system lists them. The first expected is what Windows loads.</summary>
    [Theory]
    [InlineData("App.sln", "Zeta.sln", "Mid.sln", "App.sln")]
    [InlineData("A.sln", "b.sln", "C.sln", "A.sln")]
    [InlineData("b.sln", "C.sln", "b.sln")]                        // letter case is not looked at
    [InlineData("Main2.sln", "Main_2.sln", "Main2.sln")]
    [InlineData("MainX.sln", "Main_.sln", "MainX.sln")]            // `_` is after the capitals, as Windows compares, and not between the cases
    [InlineData("mainx.sln", "Main_.sln", "mainx.sln")]
    [InlineData("App-Old.sln", "App.Tests.sln", "App.sln", "App-Old.sln")]
    [InlineData("App.sln", "App.Tests.sln", "App.sln")]
    [InlineData("Z.slnx", "A.sln", "Z.slnx")]                      // .slnx before .sln
    [InlineData("B.slnx", "Z.slnx", "A.sln", "B.slnx")]
    public void Of_Several_In_The_Root_The_First_By_Name_Is_Taken_However_They_Are_Listed(string expected, params string[] files)
    {
        foreach (var file in files) Write(file, "");

        foreach (var listed in Orders)
            Assert.Equal(expected, Path.GetFileName(new SolutionAttribute().LocateSolutionFor(ScratchRoot(), listed).Value));
        // And with the order this file system has them in.
        Assert.Equal(expected, Path.GetFileName(new SolutionAttribute().LocateSolutionFor(ScratchRoot()).Value));
    }

    /// <summary>What was loaded on Windows until now: the first the directory lists. If NTFS and the comparison part, this says so.</summary>
    [Fact]
    public void On_Windows_The_Choice_Is_The_First_The_Directory_Lists()
    {
        if (!OperatingSystem.IsWindows() || new DriveInfo(Path.GetPathRoot(_scratch)!).DriveFormat != "NTFS") return;
        const string Characters = "abcXYZ019._- +()[]~!@#$%&',;=`äÖßéñ";
        var random = new Random(385);
        for (var i = 0; i < 400; i++)
            Write(new string([.. Enumerable.Range(0, random.Next(1, 5)).Select(_ => Characters[random.Next(Characters.Length)])]) + "x.sln", "");
        var files = Directory.GetFiles(_scratch).Select(f => Path.GetFileName(f)).ToArray();

        // The first of all, the first without the first ten, and so on.
        for (var i = 0; i < files.Length; i += 10)
        {
            var from = i;
            var chosen = new SolutionAttribute().LocateSolutionFor(ScratchRoot(), l => l.Where(f => Array.IndexOf(files, Path.GetFileName(f)) >= from).Reverse());
            Assert.Equal(files[i], Path.GetFileName(chosen.Value));
        }
    }

    /// <summary>The walk, the last directory first, is the one there was on Windows; only the ten first are named.</summary>
    [Fact]
    public void The_Solutions_Below_The_Root_Are_Named_In_One_Order_However_They_Are_Listed()
    {
        foreach (var file in new[] { "src/b.sln", "src/A.sln", "src/C.slnx", "Other/Z.sln", "src/deep/D.sln", "lib/L.sln" }) Write(file, "");

        foreach (var listed in Orders)
        {
            string[] expected = ["src/A.sln", "src/b.sln", "src/C.slnx", "src/deep/D.sln", "Other/Z.sln", "lib/L.sln"];
            Assert.Equal(expected, SolutionAttribute.FindInSubtree(ScratchRoot(), listed).Select(p => Path.GetRelativePath(_scratch, p.Value).Replace('\\', '/')));
            var message = Assert.Throws<InvalidOperationException>(() => new SolutionAttribute().LocateSolutionFor(ScratchRoot(), listed)).Message;
            Assert.Contains(string.Join("\n  ", expected.Select(e => Path.Combine(_scratch, e.Replace('/', Path.DirectorySeparatorChar)))), message, StringComparison.Ordinal);
        }
    }

    private static readonly Func<IEnumerable<string>, IEnumerable<string>>[] Orders =
    [
        entries => entries.Order(StringComparer.Ordinal),
        entries => entries.OrderDescending(StringComparer.Ordinal),
        entries => entries.OrderBy(e => e.Length).ThenByDescending(e => e, StringComparer.Ordinal),
    ];

    // ---- .slnx ----

    [Fact]
    public void Slnx_With_Single_Project_Resolves_Project_Path()
    {
        var slnx = Write("My.slnx", """
            <Solution>
              <Project Path="src/Foo/Foo.csproj" />
            </Solution>
            """);
        var sln = Solution.Load(slnx);
        Assert.Equal("My", sln.Name);
        Assert.Single(sln.Projects);
        Assert.Equal("Foo", sln.Projects[0].Name);
        Assert.EndsWith(Path.Combine("src", "Foo", "Foo.csproj"), sln.Projects[0].Path.Value);
    }

    [Fact]
    public void Slnx_Project_Path_With_Backslashes_Is_Read_On_Every_Platform()   // #247
    {
        var slnx = Write("My.slnx", """
            <Solution>
              <Project Path="src\Foo\Foo.csproj" />
            </Solution>
            """);
        var project = Assert.Single(Solution.Load(slnx).Projects);
        Assert.Equal("Foo", project.Name);
        Assert.Equal(Path.Combine(Path.GetFullPath(_scratch), "src", "Foo", "Foo.csproj"), project.Path.Value);
    }

    [Fact]
    public void Slnx_Folders_Are_Tracked_And_Apply_To_Nested_Projects()
    {
        var slnx = Write("My.slnx", """
            <Solution>
              <Folder Name="/src/">
                <Project Path="src/A/A.csproj" />
                <Project Path="src/B/B.csproj" />
              </Folder>
              <Folder Name="/tests/">
                <Project Path="tests/A.Tests/A.Tests.csproj" />
              </Folder>
            </Solution>
            """);
        var sln = Solution.Load(slnx);
        Assert.Equal(3, sln.Projects.Count);
        Assert.Contains(sln.Folders, f => f.Name == "/src/");
        Assert.Contains(sln.Folders, f => f.Name == "/tests/");
        var a = sln.GetProject("A");
        Assert.NotNull(a);
        Assert.Equal("/src/", a!.SolutionFolderPath);
    }

    [Fact]
    public void Slnx_Empty_Solution_Has_No_Projects_Or_Folders()
    {
        var slnx = Write("Empty.slnx", "<Solution></Solution>");
        var sln = Solution.Load(slnx);
        Assert.Empty(sln.Projects);
        Assert.Empty(sln.Folders);
    }

    [Fact]
    public void Slnx_With_Files_Folder_Does_Not_Surface_Files_As_Projects()
    {
        var slnx = Write("My.slnx", """
            <Solution>
              <Folder Name="/Solution Items/">
                <File Path="README.md" />
              </Folder>
              <Folder Name="/src/">
                <Project Path="src/Foo/Foo.csproj" />
              </Folder>
            </Solution>
            """);
        var sln = Solution.Load(slnx);
        Assert.Single(sln.Projects);
        Assert.Equal("Foo", sln.Projects[0].Name);
    }

    // ---- .sln (legacy) ----

    [Fact]
    public void Sln_Single_Project_Round_Trips()
    {
        var sln = Write("Legacy.sln",
            "Microsoft Visual Studio Solution File, Format Version 12.00\n" +
            "# Visual Studio Version 17\n" +
            "Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Foo\", \"src\\Foo\\Foo.csproj\", \"{11111111-2222-3333-4444-555555555555}\"\n" +
            "EndProject\n" +
            "Global\nEndGlobal\n");
        var solution = Solution.Load(sln);
        Assert.Single(solution.Projects);
        Assert.Equal("Foo", solution.Projects[0].Name);
        Assert.EndsWith(Path.Combine("src", "Foo", "Foo.csproj"), solution.Projects[0].Path.Value);
    }

    [Fact]
    public void Sln_Solution_Folders_Are_Tracked_Not_As_Projects()
    {
        var sln = Write("Legacy.sln",
            "Microsoft Visual Studio Solution File, Format Version 12.00\n" +
            "Project(\"{2150E333-8FDC-42A3-9474-1A3956D46DE8}\") = \"Solution Items\", \"Solution Items\", \"{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}\"\n" +
            "EndProject\n" +
            "Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Foo\", \"src\\Foo\\Foo.csproj\", \"{11111111-2222-3333-4444-555555555555}\"\n" +
            "EndProject\n");
        var solution = Solution.Load(sln);
        Assert.Single(solution.Projects);  // Foo only
        Assert.Single(solution.Folders);   // Solution Items
    }

    // ---- Failure modes ----

    [Fact]
    public void Load_Throws_On_Missing_File()
    {
        var missing = AbsolutePath.Create(Path.Combine(_scratch, "nope.slnx"));
        Assert.Throws<InvalidOperationException>(() => Solution.Load(missing));
    }

    [Fact]
    public void Load_Throws_On_Unsupported_Extension()
    {
        var fake = Write("Weird.txt", "");
        Assert.Throws<InvalidOperationException>(() => Solution.Load(fake));
    }

    // ---- GetProject ----

    [Fact]
    public void GetProject_Is_Case_Insensitive()
    {
        var slnx = Write("My.slnx", """
            <Solution>
              <Project Path="src/Foo/Foo.csproj" />
            </Solution>
            """);
        var sln = Solution.Load(slnx);
        Assert.NotNull(sln.GetProject("foo"));
        Assert.NotNull(sln.GetProject("FOO"));
    }

    [Fact]
    public void GetProject_Returns_Null_For_Unknown_Name()
    {
        var slnx = Write("My.slnx", "<Solution></Solution>");
        var sln = Solution.Load(slnx);
        Assert.Null(sln.GetProject("Missing"));
    }

    [Fact]
    public void Solution_Converts_To_Its_Path_For_String_Taking_Apis()
    {
        // NUKE parity: `SetProject(Solution)` passes the solution file's path (the migrator's SetProjectFile row).
        var sln = Write("Legacy.sln", "Microsoft Visual Studio Solution File, Format Version 12.00\nGlobal\nEndGlobal\n");
        var solution = Solution.Load(sln);

        string asString = solution;

        Assert.Equal(sln.Value, asString);
        Assert.Equal(solution.Path.Value, Takes(solution));
        static string Takes(string project) => project;
    }
}
