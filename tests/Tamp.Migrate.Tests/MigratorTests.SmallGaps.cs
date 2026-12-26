using System.Text.RegularExpressions;
using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

// A parameter with the name of one of Tamp's switches, null in a profile's file, labels, and --root where the build is started (#383).
public sealed partial class MigratorTests
{
    private const string SwitchRuleId = "injection.parameter-switch";

    private static IReadOnlyDictionary<string, string> TampSwitches => Mapping.Rules.Single(r => r.Id == SwitchRuleId).Keys;

    // Every `--x` that Tamp takes for itself, in its own source.
    [Fact]
    public void The_Switches_Are_Those_Of_Tamp()
    {
        var source = File.ReadAllText(Path.Combine(ComponentsTests.RepositoryRoot(), "src", "Tamp.Core", "TampBuild.cs"));
        var from = source.IndexOf("switch (key)", StringComparison.Ordinal);
        var parsed = Regex.Matches(source[from..source.IndexOf("parameterKeys.Contains(key)", from, StringComparison.Ordinal)], "case \"([a-z-]+)\":").Select(m => m.Groups[1].Value);
        var before = Regex.Matches(source, "a == \"--([a-z-]+)\"|args.Contains\\(\"--([a-z-]+)\"\\)").Select(m => m.Groups[1].Value + m.Groups[2].Value);

        Assert.Equal(parsed.Concat(before).Distinct().Order(StringComparer.Ordinal), TampSwitches.Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("[Parameter] readonly string List;", "List", "list", "LIST", "list-value")]
    [InlineData("[Parameter] string SkipDeps { get; set; }", "SkipDeps", "skip-deps", "SKIP_DEPS", "skip-deps-value")]
    [InlineData("[Parameter(Name = \"plan\")] readonly string Which;", "Which", "plan", "WHICH", "plan-value")]
    public void A_Parameter_Named_Like_A_Switch_Of_Tamps_Is_Marked(string member, string name, string option, string variable, string free)
    {
        var result = WithParameterFiles($"    {member}\n");
        var marker = $"{name}: --{option} is a switch of Tamp's own: it {TampSwitches[option]}. The parameter only gets the text beside that, also when just Tamp's switch was meant. "
            + $"Give it another name, [Parameter(Name = \"{free}\")], and pass --{free} in what starts the build. The environment variable {variable} works as it is.";
        Assert.Equal(marker, One(result, SwitchRuleId));
        Assert.Contains($"    // TAMP-MIGRATE({SwitchRuleId}): {marker}\n    ", result.Files[0].Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[Parameter] readonly string Lists;")]
    [InlineData("[Parameter(Name = \"items\")] readonly string List;")]
    [InlineData("[Parameter(Name = \"List\")] readonly string Which;")] // Tamp compares to the letter
    [InlineData("[Parameter] readonly string Target;")] // NUKE's switch, and not one of Tamp's
    [InlineData("[Parameter] [Secret] readonly string List;")] // a secret has no switch
    [InlineData("readonly string List;")]
    public void Another_Name_Is_Not(string member) =>
        Assert.DoesNotContain(WithParameterFiles($"    {member}\n").Report.Sites, s => s.RuleId == SwitchRuleId);

    [Theory]
    [InlineData("bool", "List", true, false)]
    [InlineData("int?", "Skip", false, false)]
    [InlineData("string[]", "List", true, true)]
    [InlineData("string[]", "Format", true, true)]
    public void Its_Marker_Says_When_The_Type_Stops_The_Build(string type, string name, bool verify, bool text)
    {
        var result = WithParameterFiles($"    [Parameter] readonly {type} {name};\n");
        var marker = One(result, SwitchRuleId);
        Assert.Contains($"a text that Tamp can't make a {type.TrimEnd('?')} of stops the build", marker, StringComparison.Ordinal);
        Assert.Equal(verify, marker.Contains("--verify", StringComparison.Ordinal));
        Assert.Equal(text, marker.Contains("(injection.parameter-type)", StringComparison.Ordinal));
        if (text) Assert.Contains($"(Name = \"{name.ToLowerInvariant()}-value\", EnvironmentVariable = \"{name.ToUpperInvariant()}\")", One(result, ParameterType), StringComparison.Ordinal);
    }

    // The person who took the marker away has decided.
    [Fact]
    public void A_Migrated_Build_Gets_No_Switch_Marker() =>
        Assert.DoesNotContain(new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", "using Tamp;\nclass Build : TampBuild\n{\n    [Parameter] readonly string List;\n}\n")]).Report.Sites, s => s.RuleId == SwitchRuleId);

    [Fact]
    public void In_An_Interface_It_Comes_After_The_Build_Class() =>
        Assert.EndsWith(" (injection.parameter-unbound).", One(WithParameterFiles("}\ninterface IComp : INukeBuild\n{\n    [Parameter] string Events => TryGetValue(() => Events);\n"), SwitchRuleId), StringComparison.Ordinal);

    [Fact]
    public void A_Prefix_Of_NUKEs_Is_A_Free_Name() =>
        Assert.Contains("[Parameter(Name = \"my-list\")]", One(new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", "using Nuke.Common;\n[ParameterPrefix(\"My\")]\nclass Build : NukeBuild\n{\n    [Parameter] readonly string List;\n}\n")]), SwitchRuleId), StringComparison.Ordinal);

    [Fact]
    public void No_Other_Marker_Advises_Tamps_Switch()
    {
        var file = One(WithValue("    [Parameter] readonly string List;\n", "List"), FileRule);
        Assert.Contains("or pass it with the environment variable LIST (--list is a switch of Tamp's own: injection.parameter-switch) in what starts the build.", file, StringComparison.Ordinal);

        var renamed = One(WithParameterFiles("    [Parameter(Name = \"List\")] readonly string Which;\n"), "injection.parameter-name");
        Assert.Contains("NUKE's --list is --List in Tamp, where --list is a switch of its own. ", renamed, StringComparison.Ordinal);
        Assert.Contains("To keep NUKE's variable, write [Parameter(..., EnvironmentVariable = \"LIST\")].", renamed, StringComparison.Ordinal);

        var unclaimed = One(WithValue("", "Format"), KeyRule);
        Assert.Contains("with the environment variable FORMAT (--format is a switch of Tamp's own)", unclaimed, StringComparison.Ordinal);
    }

    // Run with NUKE 9.0.4: string, bool, bool?, int and string[] all go back to the default in code.
    [Fact]
    public void Null_In_A_Profile_Hides_The_Value()
    {
        const string member = "    [Parameter] readonly string Feed;\n";
        var one = One(WithParameterFiles(member, (Default, $"{{ \"Feed\": \"{Plain}\" }}"), (Dev, "{ \"Feed\": null }")), FileRule);
        Assert.Contains($" In a run with the profile dev it had that default in NUKE too: {Dev} has null for it, which hides the value of a file read before.{InCode}", one, StringComparison.Ordinal);
        Assert.Contains($"from {Default} when", one, StringComparison.Ordinal);
        Assert.DoesNotContain(Plain, one, StringComparison.Ordinal);

        var two = One(WithParameterFiles(member, (Default, "{ \"Feed\": 1 }"), (Dev, "{ \"Feed\": null }"), (".nuke/parameters.ci.json", "{ \"Feed\": null }")), FileRule);
        Assert.Contains($"with the profile ci or dev it had that default in NUKE too: .nuke/parameters.ci.json and {Dev} have null", two, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{ \"Feed\": null }", "{ \"Feed\": 1 }", true)] // the default file is read first
    [InlineData("{ \"Feed\": 1 }", "{ \"Other\": null }", true)]
    [InlineData("{ \"Feed\": null }", "{ \"Feed\": null }", false)]
    [InlineData("{}", "{ \"Feed\": null }", false)]
    public void Null_That_Hides_Nothing_Is_Not_Mentioned(string file, string profile, bool marked)
    {
        var sites = WithParameterFiles("    [Parameter] readonly string Feed;\n", (Default, file), (Dev, profile)).Report.Sites.Where(s => s.RuleId == FileRule).ToList();
        Assert.Equal(marked ? 1 : 0, sites.Count);
        Assert.All(sites, s => Assert.DoesNotContain("null", s.Marker!, StringComparison.Ordinal));
    }

    [Fact]
    public void A_Label_Is_The_Builds_Own()
    {
        const string body = "    void M()\n    {\n        var i = 0;\n        Continue:\n        RootDirectory:\n        IsLocalBuild:\n        Host:\n        if (i++ < 1) goto Continue;\n        if (i++ < 2) goto RootDirectory;\n        if (i++ < 3) goto IsLocalBuild;\n        goto Host;\n    }\n";
        var result = WithParameterFiles(body);
        Assert.Contains(body, result.Files[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Report.Sites, s => s.Marker is not null);
    }

    [Fact]
    public void What_A_Goto_Case_Names_Is_Not_A_Label() =>
        Assert.Contains("(boilerplate.build-members)", WithParameterFiles("    void M(bool b)\n    {\n        switch (b)\n        {\n            case true:\n                goto case Continue;\n        }\n    }\n").Files[0].Text, StringComparison.Ordinal);

    private static MigrationResult Started(string file, string text, string marks = ".nuke .git", string build = "build", params (string Path, string Text)[] more)
    {
        var all = more.Append((file, text)).ToDictionary(f => f.Item1, f => f.Item2);
        return new NukeMigrator(Mapping, new MigrationOptions(BuildDirectory: build)) { RootMarks = marks.Split(' ', StringSplitOptions.RemoveEmptyEntries) }
            .Migrate([new SourceFile($"{build}/Build.cs", "using Nuke.Common;\nusing Nuke.Common.IO;\n" + OneClass)], all.Keys, all.GetValueOrDefault);
    }

    private const string InTamp = "NUKE takes its root directory from that, before .nuke. Tamp doesn't: it stops on such a switch, and ignores such a variable.";

    [Theory]
    [InlineData("build.sh", "dotnet run --project build -- --root src \"$@\"", "--root src")]
    [InlineData("build.sh", "dotnet run -- --root \"$(dirname \"$0\")/my src\" \"$@\"", "--root \"$(dirname \"$0\")/my src\"")]
    [InlineData("build.sh", "dotnet run -- --Root 'a b' x", "--root 'a b'")]
    [InlineData("build.sh", "dotnet run --project build -- -root src", "-root src")]
    [InlineData("build.ps1", "nuke -Root src", "-root src")]
    [InlineData("build.sh", "export ROOT=src", "ROOT=src")]
    [InlineData("build.sh", "export CI=true Root=src", "Root=src")]
    [InlineData("build.sh", "CI=true ROOT=src dotnet run --project build", "ROOT=src")]
    [InlineData("build.sh", "ROOT=src; export PATH ROOT", "ROOT=src")]
    [InlineData("build.sh", "export NukeRoot=src", "NukeRoot=src")]
    [InlineData("build.cmd", "if not defined ROOT set \"ROOT=C:\\my src\"", "ROOT=C:\\my src")]
    [InlineData("build.ps1", "$env:Root = 'src'", "Root='src'")]
    [InlineData("azure-pipelines.yml", "variables:\n  # why\n  root: src\nsteps:\n- script: ./build.cmd", "root: src")]
    [InlineData(".github/workflows/ci.yml", "env:\n\n  ROOT: src\nrun: nuke", "ROOT: src")]
    [InlineData("build.sh", "dotnet run -- --root", "--root")]
    [InlineData("build.sh", "dotnet run -- --root --skip", "--root")]
    [InlineData("build.sh", "(dotnet run -- --root src)", "--root src")]
    [InlineData("build.sh", "export NUKE_ROOT=\"$PWD/src\"", "NUKE_ROOT=\"$PWD/src\"")]
    [InlineData("build.sh", "NUKE_ROOT=src TOKEN=abc dotnet run", "NUKE_ROOT=src")]
    [InlineData("build.cmd", "set NUKE_ROOT=C:\\my src", "NUKE_ROOT=C:\\my src")]
    [InlineData("build.cmd", "dotnet run -- --root %~dp0src %*", "--root %~dp0src")]
    [InlineData("build.ps1", "$env:NUKE_ROOT = \"src\"", "NUKE_ROOT=\"src\"")]
    [InlineData("build.ps1", "$a = @(\"--root\", \"src\")", "--root \"src\"")]
    [InlineData(".github/workflows/ci.yml", "  NUKE_ROOT: ${{ github.workspace }}/a b # why", "NUKE_ROOT: ${{ github.workspace }}/a b")]
    [InlineData(".github/workflows/ci.yml", "  - run: ./build.sh Test --root src", "--root src")]
    [InlineData("azure-pipelines.yml", "  - script: nuke --root src", "--root src")]
    [InlineData("Jenkinsfile", "sh 'dotnet run --project build -- --root src'", "--root src")]
    public void A_Root_From_What_Starts_The_Build_Is_Shown_As_Written(string file, string line, string written)
    {
        var result = Started(file, $"first\r\n{line}\r\n");
        var at = 2 + (line.Split(written)[0].Split('\n').Length - 1);
        var here = $"{file} (line {at}) has {written}. {InTamp}";
        Assert.Equal(here, Assert.Single(result.Report.Sites, s => s.RuleId == RootRule && s.File == file && s.Line == at).Marker);
        Assert.StartsWith($"RootDirectory can be another folder in Tamp. {here} Its root is the nearest folder with .git, .tamp or a solution in it, from the build's folder upwards. Here that is the folder that was migrated, because of .git. ",
            Assert.Single(result.Report.Sites, s => s.RuleId == RootRule && s.File == "build/Build.cs").Marker, StringComparison.Ordinal);
        Assert.Contains($"// TAMP-MIGRATE({RootRule}): RootDirectory can be", result.Files[0].Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("build.sh", "# dotnet run -- --root src")]
    [InlineData("build.cmd", "REM set NUKE_ROOT=src")]
    [InlineData("build.sh", "echo \"use --root src\"")]
    [InlineData("build.sh", "dotnet run -- --root=src")] // NUKE 9.0.4 doesn't take it
    [InlineData("build.sh", "dotnet run -- --root-suffix src")]
    [InlineData("build.sh", "cd \"$NUKE_ROOT\"; x=${NUKE_ROOT:-src}")]
    [InlineData("build.cmd", "if \"%NUKE_ROOT%\"==\"\" exit")]
    [InlineData("build.sh", "MY_NUKE_ROOT=src")]
    [InlineData("build.sh", "export MY_ROOT=src")]
    [InlineData("build.sh", "ROOT=$(pwd)\ncd \"$ROOT\"\ndotnet run --project build")]
    [InlineData("build.sh", "ROOT=src; dotnet run --project build")]
    [InlineData("build.sh", "ROOT=src cp a b")]
    [InlineData("build.sh", "nukeRoot=src")]
    [InlineData("build.ps1", "$Root = 'src'")]
    [InlineData("build.ps1", "New-PSDrive -Name build -PSProvider FileSystem -Root src")]
    [InlineData("build.ps1", "Do-It @{ Root = 'src' }")]
    [InlineData("build.sh", "dotnet run -- --root:src")]
    [InlineData(".github/workflows/ci.yml", "with:\n  root: src\nrun: nuke")]
    [InlineData(".github/workflows/ci.yml", "env:\n  ROOT: src\nrun: npm test")]
    [InlineData(".github/workflows/ci.yml", "root: src\nrun: nuke")]
    [InlineData(".github/workflows/ci.yml", "  - run: pytest --root src")] // not NUKE's
    [InlineData("other.sh", "nuke --root src")]
    [InlineData("tools/build.sh", "nuke --root src")]
    public void Anything_Else_Is_Not_A_Root(string file, string line) =>
        Assert.DoesNotContain(Started(file, line + "\n").Report.Sites, s => s.RuleId == RootRule);

    // NUKE 9.0.4's own, with the names that `nuke :setup` puts in.
    [Theory]
    [InlineData("build.sh")]
    [InlineData("build.cmd")]
    [InlineData("build.ps1")]
    public void The_Scripts_Of_NUKEs_Setup_Give_No_Root(string file)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "nuke-templates", file)).Replace("_BUILD_DIRECTORY_", "build", StringComparison.Ordinal)
            .Replace("_BUILD_PROJECT_NAME_", "_build", StringComparison.Ordinal).Replace("_ROOT_DIRECTORY_", ".", StringComparison.Ordinal);
        Assert.Contains("build", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Started(file, text).Report.Sites, s => s.RuleId == RootRule);
    }

    // Run with NUKE 9.0.4: with --root other it reads other/.nuke/parameters.json, and never the one here.
    [Theory]
    [InlineData("nuke --root other\n", false)]
    [InlineData("export NUKE_ROOT=other\n", false)]
    [InlineData("nuke\n", true)]
    public void The_Solution_Is_Not_Taken_From_A_File_That_NUKE_May_Not_Have_Read(string script, bool written)
    {
        var files = new Dictionary<string, string> { [Default] = "{ \"Solution\": \"src/In.sln\" }", ["src/In.sln"] = "", ["build.sh"] = script };
        MigrationResult Of(string source) => new NukeMigrator(Mapping) { RootMarks = [".nuke", ".git"] }.Migrate([new SourceFile("build/Build.cs", source)], files.Keys, files.GetValueOrDefault);
        const string why = "Not written in: what starts the build gives the root directory (boilerplate.root-directory), and NUKE read only the parameters file in that folder, which can be another one with another solution.";

        var plain = Of(NukeHeader + "    [Solution] readonly Solution Solution;\n}\n");
        var component = Of("using Nuke.Common;\nusing Nuke.Components;\nclass Build : NukeBuild, IHazSolution\n{\n}\n");
        foreach (var text in new[] { plain.Files[0].Text, component.Files[0].Text })
        {
            Assert.Equal(written, text.Contains("[Solution(\"src/In.sln\")]", StringComparison.Ordinal));
            Assert.Equal(!written, text.Contains(why, StringComparison.Ordinal));
        }
        if (!written) Assert.EndsWith(why, One(plain, SolutionRule), StringComparison.Ordinal);

        var again = Of(plain.Files[0].Text);
        Assert.Equal(plain.Files[0].Text, again.Files[0].Text);
    }

    [Theory]
    [InlineData("build/packages.lock.json", "{ \"dependencies\": { \"net10.0\": { \"Nuke.Common\": {} } } }", true)]
    [InlineData("build/packages._build.lock.json", "{ \"nuke.common\": {} }", true)]
    [InlineData("build/packages.lock.json", "{ \"Tamp.Core\": {} }", false)]
    [InlineData("src/packages.lock.json", "{ \"Nuke.Common\": {} }", false)]
    public void A_Lock_File_Of_NUKEs_Has_To_Be_Made_Again(string file, string text, bool said)
    {
        var site = Started(file, text).Report.Sites.SingleOrDefault(s => s.RuleId == "boilerplate.lock-file");
        Assert.Equal(said ? file : null, site?.File);
        if (!said) return;
        Assert.Contains("Run dotnet restore --force-evaluate on the build project and commit the file.", site!.Marker, StringComparison.Ordinal);
        Assert.Contains("NU1004", site.Marker, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Long_Root_Is_Cut_And_Many_Are_Counted()
    {
        var marker = Assert.Single(Started("build.sh", $"NUKE_ROOT={new string('x', 200)}\n--root a\n--root b\n--root c\n--root d\n").Report.Sites, s => s.RuleId == RootRule && s.File == "build/Build.cs").Marker!;
        Assert.Contains($"NUKE_ROOT={new string('x', 80)}...; build.sh (line 2) has --root a; build.sh (line 3) has --root b; and 2 more, in the report. ", marker, StringComparison.Ordinal);
    }

    [Fact]
    public void It_Is_In_The_Marker_For_Another_Root_Too()
    {
        string Marker(string marks) => Assert.Single(Started("build.sh", "nuke --root src\n", marks).Report.Sites, s => s.RuleId == RootRule && s.File == "build/Build.cs").Marker!;
        var other = Marker(".nuke ../.git");
        Assert.StartsWith("RootDirectory is another folder in Tamp. NUKE's root directory was the folder that was migrated, which has .nuke.", other, StringComparison.Ordinal);
        Assert.EndsWith($" That is without what starts the build: build.sh (line 1) has --root src. {InTamp} Where that is another folder, it is the one to get back, and NUKE read .nuke/parameters.json only there.", other, StringComparison.Ordinal);
        Assert.Contains(" There is none here. ", Marker(""), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Migrated_Build_Gets_No_Root_Marker()
    {
        var once = Started("build.sh", "nuke --root src\n");
        var again = new NukeMigrator(Mapping) { RootMarks = [".git"] }.Migrate(once.Files, ["build.sh"], _ => "nuke --root src\n");
        Assert.Equal(once.Files[0].Text, again.Files[0].Text);
        Assert.DoesNotContain(again.Report.Sites, s => s.File == "build.sh" && s.RuleId == RootRule);
    }
}
