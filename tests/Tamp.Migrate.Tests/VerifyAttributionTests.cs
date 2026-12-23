using Tamp.Migrate.Mapping;
using Tamp.Migrate.Rewriting;
using Tamp.Migrate.Verify;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// <c>--verify</c>'s attribution (tamp-build/tamp#198) from canned diagnostics: no build, no SDK, no network.
/// Each error is placed by the text it underlines, so a test reads as "this error, on this code".
/// </summary>
public sealed class VerifyAttributionTests
{
    private const string File = "build/Build.cs";

    private static readonly MigrationMapping Mapping = MigrationMapping.LoadEmbedded();

    // ------------------------------------------------------------------ in place

    [Fact]
    public void An_Error_Inside_A_Marked_Statement_Is_Flagged_In_Place()
    {
        var source = Lines(
            "class Build",
            "{",
            "    void Compile()",
            "    {",
            "        // TAMP-MIGRATE(logging.serilog): rewrite as an interpolated string",
            "        Log.Information(\"x\");",
            "        Other.Call();",
            "    }",
            "}");

        var errors = Attribute(source, Error(source, "Log", "CS0103"), Error(source, "Other", "CS0103"));

        Assert.Equal(new FlaggedBy(FlaggedVia.Marker, "logging.serilog", File, 5), errors[0].FlaggedBy);
        Assert.Null(errors[1].FlaggedBy); // the next statement has no marker: it is not under this one
    }

    [Fact]
    public void A_Marker_On_A_Member_Covers_The_Member_And_The_Innermost_Marker_Wins()
    {
        var source = Lines(
            "class Build",
            "{",
            "    // TAMP-MIGRATE(target_dsl.only-when): evaluated once",
            "    Target Publish => _ => _",
            "        .OnlyWhen(() => Missing.Condition)",
            "        .Executes(() =>",
            "        {",
            "            // TAMP-MIGRATE(logging.serilog): rewrite",
            "            Log.Information(\"x\");",
            "        });",
            "",
            "    Target Other => _ => _.Executes(() => Elsewhere.Call());",
            "}");

        var errors = Attribute(source, Error(source, "Missing", "CS0103"), Error(source, "Log", "CS0103"), Error(source, "Elsewhere", "CS0103"));

        Assert.Equal(new FlaggedBy(FlaggedVia.Marker, "target_dsl.only-when", File, 3), errors[0].FlaggedBy);
        Assert.Equal(new FlaggedBy(FlaggedVia.Marker, "logging.serilog", File, 8), errors[1].FlaggedBy);
        Assert.Null(errors[2].FlaggedBy); // a marker on one member says nothing about the next
    }

    [Fact]
    public void A_Marked_Using_Covers_Its_Own_Error()
    {
        var source = Lines(
            "// TAMP-MIGRATE(boilerplate.usings): this namespace has no Tamp mapping.",
            "using Nuke.Common.Git;",
            "using Nuke.Common.Utilities;",
            "class Build { }");

        var errors = Attribute(source, Error(source, "Nuke", "CS0246"), Error(source, "Nuke", "CS0246", occurrence: 2));

        Assert.Equal(new FlaggedBy(FlaggedVia.Marker, "boilerplate.usings", File, 1), errors[0].FlaggedBy);
        Assert.Null(errors[1].FlaggedBy); // a NUKE using the rewriter kept without a marker is a gap, even with a project marker
    }

    // ------------------------------------------------------------------ a marker above a type

    /// <summary>
    /// A marker above the build class is about one entry in its header, not about the class. Plain containment
    /// would let it swallow every error in the build class; the NtfyCator baseline had six CS0535 on the
    /// other interfaces of the base list that would have read as flagged, turning 16 unflagged into 10.
    /// </summary>
    [Fact]
    public void A_Marker_Above_A_Class_Claims_Only_The_Base_List_Entries_Its_Rule_Names()
    {
        var source = Lines(
            "// TAMP-MIGRATE(components.unshipped): Tamp.Components doesn't ship this component.",
            "class Build : TampBuild,",
            "    IHazGitRepository,",
            "    ICompile,",
            "    IPack",
            "{",
            "    void Body() => Missing.Call();",
            "}");

        var errors = Attribute(source,
            Error(source, "IHazGitRepository", "CS0246"),
            Error(source, "ICompile", "CS0535"),
            Error(source, "IPack", "CS0535"),
            Error(source, "Missing", "CS0103"),
            Error(source, "Build", "CS0534"));

        Assert.Equal(new FlaggedBy(FlaggedVia.Marker, "components.unshipped", File, 1), errors[0].FlaggedBy);
        Assert.Null(errors[1].FlaggedBy); // an interface the marker doesn't name
        Assert.Null(errors[2].FlaggedBy);
        Assert.Null(errors[3].FlaggedBy); // the class body
        Assert.Null(errors[4].FlaggedBy); // the class name itself
    }

    [Fact]
    public void A_Marker_Above_A_Class_Claims_The_Attribute_Its_Rule_Names_And_Not_The_Others()
    {
        var source = Lines(
            "// TAMP-MIGRATE(boilerplate.ci-generation): Tamp doesn't generate CI configuration.",
            "[GitHubActions(\"ci\", GitHubActionsImage.UbuntuLatest, On = new[] { GitHubActionsTrigger.Push })]",
            "[CustomGitHubActions(\"pr\", CustomImage.Latest)]",
            "class Build : TampBuild",
            "{",
            "}");

        var errors = Attribute(source,
            Error(source, "GitHubActions", "CS0246"),
            Error(source, "GitHubActionsImage", "CS0103"),
            Error(source, "GitHubActionsTrigger", "CS0103"),
            Error(source, "CustomGitHubActions", "CS0246"),
            Error(source, "CustomImage", "CS0103"));

        var marker = new FlaggedBy(FlaggedVia.Marker, "boilerplate.ci-generation", File, 1);
        Assert.Equal(marker, errors[0].FlaggedBy);
        Assert.Equal(marker, errors[1].FlaggedBy); // inside the named attribute's arguments
        Assert.Equal(marker, errors[2].FlaggedBy);
        Assert.Null(errors[3].FlaggedBy); // the user's own subclass of it: not what the rule matched
        Assert.Null(errors[4].FlaggedBy);
    }

    [Fact]
    public void A_Marker_Whose_Rule_Is_Unknown_Claims_Nothing_Of_A_Class()
    {
        var source = Lines(
            "// TAMP-MIGRATE(not.a-rule): hand-written",
            "class Build : Missing",
            "{",
            "}");

        Assert.Null(Attribute(source, Error(source, "Missing", "CS0246"))[0].FlaggedBy);
    }

    [Fact]
    public void A_Marker_Above_A_Namespace_Or_A_Closing_Brace_Claims_Nothing()
    {
        var source = Lines(
            "// TAMP-MIGRATE(boilerplate.usings): above a namespace",
            "namespace Pipeline",
            "{",
            "    class Build",
            "    {",
            "        void A() => First.Call();",
            "        // TAMP-MIGRATE(logging.serilog): the statement it was written for is gone",
            "    }",
            "}");

        Assert.Null(Attribute(source, Error(source, "First", "CS0103"))[0].FlaggedBy);
    }

    // ------------------------------------------------------------------ at a declaration

    private static readonly string Declarations = Lines(
        "class Build : TampBuild",
        "{",
        "    // TAMP-MIGRATE(injection.git-repository): Tamp's GitRepository has Branch, Commit, RemoteUrl.",
        "    [GitRepository] readonly GitRepository GitRepository;",
        "    // TAMP-MIGRATE(injection.secret): The field is now a Secret.",
        "    [Secret] readonly Secret NuGetApiKey;",
        "    // TAMP-MIGRATE(boilerplate.configuration-class): Configuration is now Tamp's built-in enum.",
        "    [Parameter] readonly Configuration Configuration;",
        "    AbsolutePath Output => RootDirectory / \"out\";",
        "",
        "    Target Publish => _ => _.Executes(() =>",
        "    {",
        "        var tagged = GitRepository.Tags.Any();",
        "        var path = Output / Configuration;",
        "        string key = NuGetApiKey;",
        "        Push(this.NuGetApiKey);",
        "        var other = repository.Tags;",
        "        var unrelated = Output.Missing;",
        "    });",
        "}");

    [Fact]
    public void An_Error_That_Names_A_Flagged_Member_Is_Flagged_At_Its_Declaration()
    {
        var errors = Attribute(Declarations,
            Error(Declarations, "Tags", "CS1061"),                      // 'GitRepository' has no 'Tags': the receiver is the field
            Error(Declarations, "Output / Configuration", "CS0019"),     // '/' on AbsolutePath and Configuration
            Error(Declarations, "NuGetApiKey", "CS0029", occurrence: 2), // Secret -> string
            Error(Declarations, "this.NuGetApiKey", "CS1503"));          // an argument

        Assert.Equal(new FlaggedBy(FlaggedVia.Declaration, "injection.git-repository", File, 3), errors[0].FlaggedBy);
        Assert.Equal(new FlaggedBy(FlaggedVia.Declaration, "boilerplate.configuration-class", File, 7), errors[1].FlaggedBy);
        Assert.Equal(new FlaggedBy(FlaggedVia.Declaration, "injection.secret", File, 5), errors[2].FlaggedBy);
        Assert.Equal(new FlaggedBy(FlaggedVia.Declaration, "injection.secret", File, 5), errors[3].FlaggedBy);
    }

    [Fact]
    public void An_Error_That_Names_No_Flagged_Member_Is_Not()
    {
        var errors = Attribute(Declarations,
            Error(Declarations, "Tags", "CS1061", occurrence: 2), // someone else's Tags: `repository.Tags`
            Error(Declarations, "Missing", "CS1061"));            // on Output, which carries no marker

        Assert.All(errors, e => Assert.Null(e.FlaggedBy));
    }

    [Fact]
    public void An_Error_On_A_Whole_Lambda_Does_Not_Ride_On_The_Names_Inside_It()
    {
        var source = Lines(
            "class Build",
            "{",
            "    // TAMP-MIGRATE(injection.secret): The field is now a Secret.",
            "    readonly Secret Key;",
            "    void Run() => Each(x => Use(Key));",
            "}");

        // CS1660-style: the lambda itself can't be converted. `Key` is in its body, and is not what failed.
        Assert.Null(Attribute(source, Error(source, "x => Use(Key)", "CS1660"))[0].FlaggedBy);
        // The same name as the failing argument is.
        Assert.NotNull(Attribute(source, Error(source, "Key", "CS1503", occurrence: 2))[0].FlaggedBy);
    }

    [Fact]
    public void A_Flagged_Type_Is_Not_A_Declaration_Other_Errors_Depend_On()
    {
        var source = Lines(
            "// TAMP-MIGRATE(components.unshipped): Tamp.Components doesn't ship this component.",
            "class Build : TampBuild, IPublish",
            "{",
            "    static int Main() => Execute<Build>();",
            "}");

        // Every error in a build mentions `Build` somewhere; the class-header marker must not account for them.
        Assert.Null(Attribute(source, Error(source, "Execute<Build>", "CS0311"))[0].FlaggedBy);
    }

    // ------------------------------------------------------------------ at the build project

    private const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup />\n  <!-- TAMP-MIGRATE(boilerplate.build-project): Review the rewritten build project. -->\n  <ItemGroup />\n</Project>\n";

    [Fact]
    public void An_Unresolved_Using_Is_Flagged_By_The_Build_Projects_Marker()
    {
        var source = Lines("using Serilog;", "using Microsoft.Build.Evaluation;", "class Build { }");
        var project = new SourceFile("build/_build.csproj", Project);

        var errors = Attribute(source, project, Error(source, "Serilog", "CS0246"), Error(source, "Build", "CS0234"));

        var marker = new FlaggedBy(FlaggedVia.BuildProject, "boilerplate.build-project", "build/_build.csproj", 3);
        Assert.Equal(marker, errors[0].FlaggedBy);
        Assert.Equal(marker, errors[1].FlaggedBy);
    }

    [Fact]
    public void Without_The_Projects_Marker_An_Unresolved_Using_Is_Unflagged()
    {
        var source = Lines("using Serilog;", "class Build { }");

        // No project at all, and a project whose marker was resolved and removed.
        Assert.Null(Attribute(source, Error(source, "Serilog", "CS0246"))[0].FlaggedBy);
        Assert.Null(Attribute(source, new SourceFile("build/_build.csproj", "<Project />"), Error(source, "Serilog", "CS0246"))[0].FlaggedBy);
    }

    [Fact]
    public void The_Projects_Marker_Accounts_For_Usings_Only()
    {
        var source = Lines(
            "using Serilog;",
            "class Build",
            "{",
            "    void Run() => Log.Information(\"x\");",
            "}");
        var project = new SourceFile("build/_build.csproj", Project);

        var errors = Attribute(source, project,
            Error(source, "Log", "CS0103"),       // a missing name: where it came from is a guess, so it isn't made
            Error(source, "Serilog", "CS8019"));  // some other error on the using

        Assert.All(errors, e => Assert.Null(e.FlaggedBy));
    }

    // ------------------------------------------------------------------ errors that can't be placed

    [Fact]
    public void An_Error_That_Cannot_Be_Placed_Is_Unflagged()
    {
        var source = Lines(
            "class Build",
            "{",
            "    // TAMP-MIGRATE(logging.serilog): rewrite",
            "    void Run() => Log.Information(\"x\");",
            "}");

        var errors = Attribute(source,
            new CompilerError(null, 0, 0, 0, 0, "CS5001", "Program does not contain a static 'Main' method"), // no location
            new CompilerError("build/Other.cs", 4, 19, 4, 22, "CS0103", "not a file of the build"),
            new CompilerError(File, 400, 1, 400, 2, "CS0103", "a line the file doesn't have"),
            new CompilerError(File, 4, 4000, 4, 4001, "CS0103", "a column the line doesn't have"));

        Assert.All(errors, e => Assert.Null(e.FlaggedBy));
        Assert.Equal(4, errors.Count);
    }

    [Fact]
    public void Markers_Are_Read_From_The_Source_As_It_Is_Now()
    {
        // An agent loop: the marker was resolved and deleted, the error under it wasn't fixed. It is unflagged now.
        var before = Lines("class Build", "{", "    // TAMP-MIGRATE(logging.serilog): rewrite", "    void Run() => Log.Information(\"x\");", "}");
        var after = Lines("class Build", "{", "    void Run() => Log.Information(\"x\");", "}");

        Assert.NotNull(Attribute(before, Error(before, "Log", "CS0103"))[0].FlaggedBy);
        Assert.Null(Attribute(after, Error(after, "Log", "CS0103"))[0].FlaggedBy);
    }

    // ------------------------------------------------------------------ helpers

    private static string Lines(params string[] lines) => string.Join("\n", lines) + "\n";

    private static IReadOnlyList<VerifiedError> Attribute(string source, params CompilerError[] errors) => Attribute(source, null, errors);

    private static IReadOnlyList<VerifiedError> Attribute(string source, SourceFile? project, params CompilerError[] errors) =>
        new ErrorAttributor([new SourceFile(File, source)], project, id => Mapping.Rules.FirstOrDefault(r => r.Id == id)?.Names ?? [])
            .Attribute(errors);

    /// <summary>An error underlining the n-th occurrence of <paramref name="text"/> (whole-word) in the source.</summary>
    internal static CompilerError Error(string source, string text, string id, int occurrence = 1, string file = File)
    {
        var index = -1;
        for (var found = 0; found < occurrence;)
        {
            index = source.IndexOf(text, index + 1, StringComparison.Ordinal);
            Assert.True(index >= 0, $"'{text}' occurs fewer than {occurrence} time(s) in the source.");
            var before = index == 0 ? ' ' : source[index - 1];
            var after = index + text.Length >= source.Length ? ' ' : source[index + text.Length];
            if (!char.IsLetterOrDigit(before) && !char.IsLetterOrDigit(after)) found++;
        }
        var line = source.AsSpan(0, index).Count('\n');
        var column = index - (source.LastIndexOf('\n', Math.Max(index - 1, 0)) is var nl and >= 0 && index > 0 ? nl + 1 : 0);
        return new CompilerError(file, line + 1, column + 1, line + 1, column + 1 + text.Length, id, $"{id} at '{text}'");
    }
}
