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

    // ------------------------------------------------------------------ what a marker on a member or a compound statement claims

    /// <summary>
    /// The reviewer's case, on canned diagnostics (VerifyCommandTests has it through the real rewriter): the
    /// marker is there for <c>.OnlyWhen(..)</c>. It has that call. It does not have its condition, the body of
    /// <c>Executes</c>, in either lambda form, or any other call of the chain.
    /// </summary>
    [Fact]
    public void A_Marker_For_One_Call_In_A_Targets_Chain_Claims_That_Call_Only()
    {
        var source = Lines(
            "class Build",
            "{",
            "    // TAMP-MIGRATE(target_dsl.only-when): evaluated once",
            "    Target Notify => _ => _",
            "        .DependsOn(MissingTarget)",
            "        .OnlyWhen(() => MissingCondition)",
            "        .Executes(() =>",
            "        {",
            "            SharedBuildHelpers.Announce(\"done\");",
            "        });",
            "",
            "    // TAMP-MIGRATE(target_dsl.only-when): evaluated once",
            "    Target Tell => _ => _.Executes(() => OtherHelpers.Announce(\"done\")).OnlyWhen(() => true);",
            "}");

        var errors = Attribute(source,
            Error(source, "MissingCondition", "CS0103"),
            Error(source, "SharedBuildHelpers", "CS0103"),
            Error(source, "MissingTarget", "CS0103"),
            Error(source, "OtherHelpers", "CS0103"),
            Error(source, "OnlyWhen", "CS1501"));

        Assert.Null(errors[0].FlaggedBy); // what the condition reads: the marker says nothing of it (#364)
        Assert.Null(errors[1].FlaggedBy); // the block of Executes
        Assert.Null(errors[2].FlaggedBy); // another call of the chain, before the one the marker is for
        Assert.Null(errors[3].FlaggedBy); // an expression lambda of another call, also before it in the chain
        Assert.Equal(new FlaggedBy(FlaggedVia.Marker, "target_dsl.only-when", File, 3), errors[4].FlaggedBy);
    }

    [Fact]
    public void A_Tools_Marker_On_A_Member_Claims_The_Call_It_Names_And_Nothing_Else_Of_The_Member()
    {
        // `tool.dotnet` is a tool family's id, not a rule with names: the marker names the call. It is not about what the call
        // is given, nor about the rest of the target's chain (#364).
        var source = Lines(
            "class Build",
            "{",
            "    // TAMP-MIGRATE(tool.dotnet): DotNetPublish has no mapping",
            "    Target Publish => _ => _",
            "        .After(MissingTarget)",
            "        .Executes(() => DotNetPublish(s => s.SetProject(MissingProject)));",
            "",
            "    // TAMP-MIGRATE(tool.dotnet): DotNetPublish has no mapping",
            "    Target Ship => _ => _",
            "        .Requires(() => DotNetPublish(MissingSetting))",
            "        .Executes(() =>",
            "        {",
            "            SharedBuildHelpers.Announce(\"done\");",
            "        });",
            "}");

        var errors = Attribute(source,
            Error(source, "MissingTarget", "CS0103"),
            Error(source, "MissingProject", "CS0103"),
            Error(source, "MissingSetting", "CS0103"),
            Error(source, "SharedBuildHelpers", "CS0103"),
            Error(source, "DotNetPublish", "CS0103", occurrence: 2),
            Error(source, "DotNetPublish", "CS0103", occurrence: 4));

        Assert.All(errors.Take(4), e => Assert.Null(e.FlaggedBy));
        Assert.Equal(new FlaggedBy(FlaggedVia.Marker, "tool.dotnet", File, 3), errors[4].FlaggedBy); // an expression lambda is the target's own code
        Assert.Equal(new FlaggedBy(FlaggedVia.Marker, "tool.dotnet", File, 8), errors[5].FlaggedBy);
    }

    /// <summary>A method's own body stays with the marker above the method: the NSwag case (<c>BuildDefaults</c>).</summary>
    [Fact]
    public void A_Marker_On_A_Method_Claims_Its_Body_But_Not_The_Blocks_Of_Lambdas_In_It()
    {
        var source = Lines(
            "class Build",
            "{",
            "    // TAMP-MIGRATE(tool.dotnet): DotNetBuildSettings now names Tamp's type, whose setters differ.",
            "    DotNetBuildSettings BuildDefaults(DotNetBuildSettings s)",
            "    {",
            "        Each(p => { InLambda.Call(); });",
            "        return s.SetAssemblyVersion(VersionPrefix);",
            "    }",
            "}");

        var errors = Attribute(source, Error(source, "SetAssemblyVersion", "CS1061") with { Message = "'DotNetBuildSettings' does not contain a definition for 'SetAssemblyVersion'" }, Error(source, "InLambda", "CS0103"));

        Assert.Equal(new FlaggedBy(FlaggedVia.Marker, "tool.dotnet", File, 3), errors[0].FlaggedBy);
        Assert.Null(errors[1].FlaggedBy);
    }

    [Fact]
    public void A_Marker_On_A_Compound_Statement_Claims_The_Header_Not_The_Body()
    {
        var source = Lines(
            "class Build",
            "{",
            "    void Run()",
            "    {",
            "        // TAMP-MIGRATE(injection.solution-all-projects): confirm",
            "        foreach (var project in Solution.AllProjects)",
            "        {",
            "            InLoop.Call();",
            "        }",
            "        // TAMP-MIGRATE(tool.dotnet): DotNetPack has no mapping",
            "        projects.ForEach(p => DotNetPack(MissingSetting, () => { InBlock.Call(); }));",
            "    }",
            "}");

        var errors = Attribute(source,
            Error(source, "AllProjects", "CS1061"),
            Error(source, "InLoop", "CS0103"),
            Error(source, "MissingSetting", "CS0103"),
            Error(source, "InBlock", "CS0103"),
            Error(source, "DotNetPack", "CS0103", occurrence: 2));

        Assert.Equal("injection.solution-all-projects", errors[0].FlaggedBy?.RuleId);
        Assert.Null(errors[1].FlaggedBy); // the loop's body: a site there has its marker there
        Assert.Null(errors[2].FlaggedBy); // what the call is given
        Assert.Null(errors[3].FlaggedBy); // a lambda's block
        Assert.Equal("tool.dotnet", errors[4].FlaggedBy?.RuleId); // an expression lambda is the statement's own code
    }

    [Fact]
    public void A_Marker_On_A_Member_Claims_Its_Call_And_The_Innermost_Marker_Wins()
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

        var errors = Attribute(source, Error(source, "OnlyWhen", "CS1501"), Error(source, "Log", "CS0103"), Error(source, "Elsewhere", "CS0103"));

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

    /// <summary>Only where the chain starts counts: an argument along the way is not what failed.</summary>
    [Fact]
    public void A_Flagged_Member_Passed_As_An_Argument_Does_Not_Flag_The_Chain()
    {
        var source = Lines(
            "class Build : TampBuild",
            "{",
            "    // TAMP-MIGRATE(boilerplate.configuration-class): Configuration is now Tamp's built-in enum.",
            "    [Parameter] readonly Configuration Configuration;",
            "    void Run()",
            "    {",
            "        var a = string.Concat(\"a\", Configuration).NoSuchMember;",
            "        var b = Configuration.NoSuchValue;",
            "        var c = Configuration.ToString().Lenght;",
            "    }",
            "}");

        var errors = Attribute(source,
            Error(source, "NoSuchMember", "CS1061"),
            Error(source, "NoSuchValue", "CS1061"),
            Error(source, "Lenght", "CS1061"));

        Assert.Null(errors[0].FlaggedBy);
        Assert.Equal("boilerplate.configuration-class", errors[1].FlaggedBy?.RuleId); // the chain starts at the member
        Assert.Equal("boilerplate.configuration-class", errors[2].FlaggedBy?.RuleId);
    }

    /// <summary>The value of <c>c ? A : B</c> is one or the other, so both have to be flagged for the error to be the marker's.</summary>
    [Fact]
    public void A_Conditional_Is_Flagged_Only_When_Both_Of_Its_Values_Are()
    {
        var source = Lines(
            "class Build : TampBuild",
            "{",
            "    // TAMP-MIGRATE(injection.secret): The field is now a Secret.",
            "    [Secret] Secret NuGetApiKey;",
            "    // TAMP-MIGRATE(injection.secret): The field is now a Secret.",
            "    [Secret] Secret MyGetApiKey;",
            "    Secret Unmarked;",
            "    string Both => IsTaggedBuild ? NuGetApiKey : MyGetApiKey;",
            "    string One => IsLocalBuild ? NuGetApiKey : Unmarked;",
            "    string Condition => MyGetApiKey ? Unmarked : Unmarked;",
            "}");

        var errors = Attribute(source,
            Error(source, "IsTaggedBuild ? NuGetApiKey : MyGetApiKey", "CS0029"),
            Error(source, "IsLocalBuild ? NuGetApiKey : Unmarked", "CS0029"),
            Error(source, "MyGetApiKey ? Unmarked : Unmarked", "CS0029"));

        Assert.Equal(new FlaggedBy(FlaggedVia.Declaration, "injection.secret", File, 3), errors[0].FlaggedBy);
        Assert.Null(errors[1].FlaggedBy);
        Assert.Null(errors[2].FlaggedBy);
    }

    /// <summary>A marker that sits on a target because of a call in its chain is not about the target.</summary>
    [Fact]
    public void A_Target_Marked_For_A_Call_In_It_Is_Not_A_Flagged_Declaration()
    {
        var source = Lines(
            "class Build : TampBuild",
            "{",
            "    // TAMP-MIGRATE(target_dsl.only-when): evaluated once",
            "    Target Notify => _ => _.OnlyWhen(() => true);",
            "    // TAMP-MIGRATE(tool.dotnet): DotNetPublish has no mapping",
            "    Target Publish => _ => _.Executes(() => DotNetPublish());",
            "    void Run()",
            "    {",
            "        var a = Describe(Notify).Lenght;",
            "        var b = Notify.NoSuchMember;",
            "        var c = Publish.NoSuchMember;",
            "    }",
            "}");

        var errors = Attribute(source,
            Error(source, "Lenght", "CS1061"),
            Error(source, "NoSuchMember", "CS1061"),
            Error(source, "NoSuchMember", "CS1061", occurrence: 2));

        Assert.All(errors, e => Assert.Null(e.FlaggedBy));
    }

    /// <summary>A name is looked up in the type that declares the flagged member, and nowhere else.</summary>
    [Fact]
    public void A_Member_Of_Another_Class_With_The_Same_Name_Is_Not_The_Flagged_One()
    {
        var source = Lines(
            "partial class Build : TampBuild",
            "{",
            "    // TAMP-MIGRATE(boilerplate.configuration-class): Configuration is now Tamp's built-in enum.",
            "    [Parameter] readonly Configuration Configuration;",
            "}",
            "partial class Build",
            "{",
            "    void Run() { var a = Configuration.InAnotherPart; }",
            "}",
            "class Helpers",
            "{",
            "    string Configuration { get; set; }",
            "    void Run() { var a = Configuration.NoSuchThing; }",
            "}");

        var errors = Attribute(source, Error(source, "InAnotherPart", "CS1061"), Error(source, "NoSuchThing", "CS1061"));

        Assert.Equal("boilerplate.configuration-class", errors[0].FlaggedBy?.RuleId); // a partial part is the same type
        Assert.Null(errors[1].FlaggedBy);
    }

    [Fact]
    public void A_Local_Or_A_Parameter_Of_The_Same_Name_Hides_The_Flagged_Member()
    {
        var source = Lines(
            "class Build : TampBuild",
            "{",
            "    // TAMP-MIGRATE(injection.secret): The field is now a Secret.",
            "    [Secret] readonly Secret ApiKey;",
            "    void Local() { var ApiKey = 1; var a = ApiKey.NoLocal; var b = this.ApiKey.NoField; }",
            "    void Parameter(int ApiKey) { var a = ApiKey.NoParameter; }",
            "    void Lambda() => Each(ApiKey => ApiKey.NoLambda);",
            "}");

        var errors = Attribute(source,
            Error(source, "NoLocal", "CS1061"), Error(source, "NoParameter", "CS1061"), Error(source, "NoLambda", "CS1061"),
            Error(source, "NoField", "CS1061"));

        Assert.Null(errors[0].FlaggedBy);
        Assert.Null(errors[1].FlaggedBy);
        Assert.Null(errors[2].FlaggedBy);
        Assert.Equal("injection.secret", errors[3].FlaggedBy?.RuleId); // `this.` says which one is meant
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

    [Theory]
    [InlineData("using Microsoft.Build.Evaluation;", "ProjectCollection", true)]
    [InlineData("using Microsoft.Build.Evaluation;", "SomethingElse", false)] // not a type NUKE is known to have brought in
    [InlineData("using System;", "ProjectCollection", false)] // nothing says that it is MSBuild's
    public void A_Type_Of_A_Package_Nuke_Brought_In_Is_Flagged_By_The_Build_Projects_Marker(string directive, string type, bool flagged)
    {
        var source = Lines(directive, "class Build", "{", $"    object X() => new {type}();", "}");
        var error = Assert.Single(Attribute(source, new SourceFile("build/_build.csproj", Project), Error(source, type, "CS0246")));
        Assert.Equal(flagged ? new FlaggedBy(FlaggedVia.BuildProject, "boilerplate.build-project", "build/_build.csproj", 3) : null, error.FlaggedBy);
        Assert.Null(Assert.Single(Attribute(source, Error(source, type, "CS0246"))).FlaggedBy); // no such marker in the project
    }

    [Fact]
    public void A_Marker_On_A_Class_Has_The_Nuke_Names_In_Its_Attributes_And_Its_Attribute_Base()
    {
        var source = Lines(
            "// TAMP-MIGRATE(boilerplate.unmapped-name): GitHubActionsImage.UbuntuLatest: text.",
            "[Mine(GitHubActionsImage.UbuntuLatest, Other.Value)]",
            "class Build { }",
            "// TAMP-MIGRATE(boilerplate.ci-generation): text.",
            "class MineAttribute : GitHubActionsAttribute { Gone X; }");

        var errors = Attribute(source, Error(source, "GitHubActionsImage", "CS0103", occurrence: 2), Error(source, "Other", "CS0103"),
            Error(source, "GitHubActionsAttribute", "CS0246"), Error(source, "Gone", "CS0246"));

        Assert.Equal("boilerplate.unmapped-name", errors[0].FlaggedBy?.RuleId);
        Assert.Null(errors[1].FlaggedBy);
        Assert.Equal("boilerplate.ci-generation", errors[2].FlaggedBy?.RuleId);
        Assert.Null(errors[3].FlaggedBy);
    }

    /// <summary>
    /// A marker that says which names it is for has those names where they stand. Many are ordinary words, and a field that
    /// is called <c>Paths</c> or has <c>[Required]</c> on it is no less the build's own: what goes wrong with it is unflagged.
    /// </summary>
    [Theory]
    [InlineData("boilerplate.unmapped-name): [Required]: text.", "[Parameter] [Required] readonly AbsolutePath Out;", "Out.ZipTo(1);", "ZipTo")]
    [InlineData("boilerplate.unmapped-name): [Required]: text.", "[Required] [Solution] readonly Solution Solution;", "Solution.SaveAs(1);", "SaveAs")]
    [InlineData("boilerplate.unmapped-name): [Required]: text.", "[Parameter] [Required] readonly string Name;", "Name.Capitalize();", "Capitalize")]
    [InlineData("boilerplate.unmapped-name): EnvironmentInfo.GetVariable: text.", "AbsolutePath Output => RootDirectory / EnvironmentInfo.GetVariable(1);", "Output.ZipTo(1);", "ZipTo")]
    [InlineData("boilerplate.unmapped-name): EnvironmentInfo.WorkingDirectory: text.", "readonly AbsolutePath Paths = EnvironmentInfo.WorkingDirectory;", "Paths.TarGZipTo(1);", "TarGZipTo")]
    [InlineData("boilerplate.unmapped-name): EnvironmentInfo.IsWin: text.", "static AbsolutePath Arguments => EnvironmentInfo.IsWin ? A : B;", "Arguments.TarGZipTo(1);", "TarGZipTo")]
    [InlineData("boilerplate.unmapped-name): Output: text.", "List<Output> Output;", "Output.ZipTo(1);", "ZipTo")]
    [InlineData("boilerplate.build-members): text.", "AbsolutePath Help => IsFailing ? A : B;", "Help.ZipTo(1);", "ZipTo")]
    public void A_Marker_About_Names_Flags_No_Declaration(string marker, string member, string use, string failing)
    {
        var source = Lines("class Build", "{", "    // TAMP-MIGRATE(" + marker, "    " + member, "    void Run() { " + use + " }", "}");
        Assert.Null(Attribute(source, Error(source, failing, "CS1061"))[0].FlaggedBy);
    }

    [Theory]
    // The name it is for, whatever else in the member has a name of the list: `Combine`, `Count` and `All` are in it.
    [InlineData("boilerplate.unmapped-name): EnvironmentInfo.IsWin: text.", "string P => EnvironmentInfo.IsWin ? A.B : System.IO.Path.Combine(Gone);", "EnvironmentInfo")]
    [InlineData("boilerplate.unmapped-name): EnvironmentInfo.IsWin: text.", "bool P => EnvironmentInfo.IsWin && Gone.Count() == 1;", "EnvironmentInfo")]
    [InlineData("boilerplate.unmapped-name): EnvironmentInfo.Variables, EnvironmentInfo.IsWin: text.", "bool Q() => EnvironmentInfo.Variables.All(x => Gone) && EnvironmentInfo.IsWin;", "EnvironmentInfo")]
    [InlineData("boilerplate.unmapped-name): LogLevel.Normal: text.", "bool L => LogLevel.Normal == Gone;", "Normal")] // Tamp has a LogLevel too
    [InlineData("boilerplate.unmapped-name): Verbosity, ProcessException: text.", "void M() { try { } catch (ProcessException e) { Gone(); } }", "ProcessException")]
    [InlineData("boilerplate.unmapped-tool): SignTool: text.", "object S => SignTool(s => Gone);", "SignTool")]
    [InlineData("boilerplate.build-members): text.", "bool F => this.IsFailing || Gone;", "IsFailing")]
    [InlineData("boilerplate.unmapped-name): [Required]: text.", "[Required] [Gone] string R;", "Required")]
    public void A_Marker_About_Names_Has_Them_Where_They_Stand_And_Nothing_Beside(string marker, string member, string name)
    {
        var source = Lines("class Build", "{", "    // TAMP-MIGRATE(" + marker, "    " + member, "}");
        var occurrence = marker.Split(name).Length; // past the one, or two, in the marker

        var errors = Attribute(source, Error(source, name, "CS0103", occurrence), Error(source, "Gone", "CS0103"));

        Assert.NotNull(errors[0].FlaggedBy);
        Assert.Null(errors[1].FlaggedBy);
    }

    [Fact]
    public void An_Enum_Value_In_An_Attribute_Of_A_Marked_Class_Is_Flagged()
    {
        var source = Lines("// TAMP-MIGRATE(boilerplate.unmapped-name): LogLevel.Normal: text.", "[Mine(LogLevel.Normal)]", "class Build { object X => LogLevel.Gone; }");
        var errors = Attribute(source, Error(source, "Normal", "CS0117", occurrence: 2), Error(source, "Gone", "CS0117"));
        Assert.NotNull(errors[0].FlaggedBy);
        Assert.Null(errors[1].FlaggedBy); // in the class, not on it
    }

    /// <summary>
    /// A file outside the build directory was left as it was for NUKE, and has no marker in it. The one in the project
    /// accounts for what NUKE's names give there; not for an error that would be unflagged in a file that was migrated.
    /// </summary>
    [Fact]
    public void A_Name_Of_Nukes_In_A_File_Outside_The_Build_Is_Flagged_By_The_Projects_Marker()
    {
        var source = Lines("using Nuke.Common;", "using Serilog;", "class Shared : NukeBuild", "{", "    AbsolutePath P => Mine(EnvironmentInfo.IsWin);", "    void M() => P.ZipTo(1);", "}");
        var project = new SourceFile("build/_build.csproj", "<Project>\n  <!-- TAMP-MIGRATE(boilerplate.outside-file): `build/Build.cs` (through a link; line 1) is outside. -->\n</Project>\n");

        CompilerError[] errors = [Error(source, "Nuke", "CS0246"), Error(source, "NukeBuild", "CS0246"), Error(source, "AbsolutePath", "CS0246"), Error(source, "EnvironmentInfo", "CS0103"),
            Error(source, "Mine", "CS0103"), Error(source, "ZipTo", "CS1061"), Error(source, "Serilog", "CS0246")];
        var flagged = Attribute(source, project, errors).Select(e => e.FlaggedBy).ToList();

        Assert.All(flagged[..4], f => Assert.Equal(new FlaggedBy(FlaggedVia.BuildProject, "boilerplate.outside-file", "build/_build.csproj", 2), f));
        Assert.All(flagged[4..], Assert.Null);
        // A marker for another file says nothing about this one.
        Assert.All(Attribute(source, project with { Text = project.Text.Replace("Build.cs", "Other.cs", StringComparison.Ordinal) }, errors), e => Assert.Null(e.FlaggedBy));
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

    /// <summary>
    /// These markers are about what happens when the build runs (#282, #280). The code under it compiles as it stands, so an
    /// error there has another cause, and stays unflagged.
    /// </summary>
    [Theory]
    [InlineData("injection.parameter-name")]
    [InlineData("injection.parameter-switch")]
    [InlineData("injection.parameter-unbound")]
    [InlineData("injection.parameter-type")]
    [InlineData("injection.parameters-file")]
    [InlineData("injection.solution-file")]
    [InlineData("boilerplate.root-directory")]
    [InlineData("target_dsl.executes-order")]
    [InlineData("target_dsl.produces-outside-root")]
    public void A_Marker_About_The_Run_Claims_No_Error(string rule)
    {
        var source = Lines(
            "class Build",
            "{",
            $"    // TAMP-MIGRATE({rule}): text.",
            "    [Parameter] readonly Missing NuGetSource;",
            "    object Use => NuGetSource;",
            $"    // TAMP-MIGRATE({rule}): text.",
            "    Target A => _ => _.Produces(Gone).Executes(() => Gone2());",
            "}");

        var errors = Attribute(source, Error(source, "Missing", "CS0246"), Error(source, "NuGetSource", "CS0103", occurrence: 2), Error(source, "Gone", "CS0103"), Error(source, "Gone2", "CS0103"));

        Assert.All(errors, e => Assert.Null(e.FlaggedBy));
    }

    /// <summary>#393: a label that the compiler can't find makes the section fall through too. Only the marker of that very goto has it.</summary>
    [Theory]
    [InlineData("goto case Old.X;", "goto case Old.X;", "CS0163", true)]
    [InlineData("goto case Old.X;", "goto case Old.X;", "CS8070", true)]
    [InlineData("goto case (int) Old.X;", "{ Go(); { goto case (int) Old.X; } }", "CS0163", true)]
    [InlineData("goto case Old.X;", "goto case Old.X;", "CS0162", false)]
    [InlineData("Go(Old.X);", "Go(Old.X);", "CS0163", false)] // falls through by itself
    [InlineData("if (Go(Old.X)) goto case 2;", "if (Go(Old.X)) goto case 2;", "CS0163", false)]
    [InlineData("goto case Old.X;", "if (Go()) goto case Old.X;", "CS0163", false)]
    [InlineData("goto Old;", "goto Old;", "CS0163", false)]
    public void A_Goto_Case_Has_The_Fall_Through_That_It_Causes(string marked, string body, string id, bool flagged)
    {
        const string marker = "                // TAMP-MIGRATE(boilerplate.unmapped-name): Old.X: NUKE's.";
        var source = Lines("class Build", "{", "    void M(int n)", "    {", "        switch (n)", "        {", "            case 1:",
            body.Replace(marked, "\n" + marker + "\n" + marked, StringComparison.Ordinal), "            case 2:", "                break;", "        }", "    }", "}");

        var errors = Attribute(source, Error(source, "case 1:", id), Error(source, "Old", "CS0103", occurrence: 2));
        Assert.Equal(flagged, errors[0].FlaggedBy is not null);
        if (flagged) Assert.Equal(errors[1].FlaggedBy, errors[0].FlaggedBy);
    }

    // `goto Continue;` with the marker of an earlier version, and a goto whose error is a field's marker's.
    [Theory]
    [InlineData("// TAMP-MIGRATE(boilerplate.build-members): text.", "goto Continue;", "Continue", "CS0159")]
    [InlineData("", "goto case GitRepository.Tags;", "Tags", "CS1061")]
    public void Any_Other_Goto_Has_No_Fall_Through(string marker, string body, string at, string id)
    {
        var source = Lines("class Build", "{", "    // TAMP-MIGRATE(injection.git-repository): text.", "    [GitRepository] readonly GitRepository GitRepository;", "    void M(int n)", "    {", "        switch (n)", "        {",
            "            case 1:", "                " + marker, "                " + body, "            case 2:", "                break;", "        }", "    }", "}");
        var errors = Attribute(source, Error(source, "case 1:", "CS0163"), Error(source, at, id));
        Assert.Equal([false, true], errors.Select(e => e.FlaggedBy is not null));
    }

    // The section before falls through by itself, and the goto has an error that isn't the marker's.
    [Fact]
    public void Another_Section_And_Another_Error_Stay_Unflagged()
    {
        var source = Lines("class Build", "{", "    void M(int n)", "    {", "        switch (n)", "        {", "            case 1:", "                Go();", "            case 2:",
            "                // TAMP-MIGRATE(boilerplate.unmapped-name): Old.X: NUKE's.", "                goto case Old.X;", "            case 3:", "                goto case Missing;", "        }", "    }", "}");
        var errors = Attribute(source, Error(source, "case 1:", "CS0163"), Error(source, "case 2:", "CS0163"), Error(source, "case 3:", "CS8070"), Error(source, "Old", "CS0103", occurrence: 2), Error(source, "Missing", "CS0103"));
        Assert.Equal([false, true, false, true, false], errors.Select(e => e.FlaggedBy is not null));
    }

    /// <summary>#369: a use of a field that became a Secret has the errors at its name, and what is assigned to it. Nothing else in the statement.</summary>
    [Fact]
    public void A_Use_Of_A_Secret_Has_Its_Own_Errors_Only()
    {
        const string use = "        // TAMP-MIGRATE(injection.secret-use): Pin: It is a Secret now.";
        var source = Lines(
            "class Other : Common",
            "{",
            "    void X()",
            "    {",
            use,
            "        Pin = 5;",
            use,
            "        Take(Pin, Missing);",
            use,
            "        Key = 7;",
            "        Pin = 9;",
            "    }",
            "}");
        const string toSecret = "Cannot implicitly convert type 'int' to 'Tamp.Secret'";

        var errors = Attribute(source, Error(source, "5", "CS0029") with { Message = toSecret }, Error(source, "Pin", "CS1503", occurrence: 4),
            Error(source, "Missing", "CS0103"), Error(source, "7", "CS0029") with { Message = toSecret }, Error(source, "5", "CS0029") with { Message = "Cannot implicitly convert type 'int' to 'string'" }, Error(source, "9", "CS0029") with { Message = toSecret });

        Assert.All(errors.Take(2), e => Assert.Equal("injection.secret-use", e.FlaggedBy?.RuleId));
        Assert.All(errors.Skip(2), e => Assert.Null(e.FlaggedBy));
    }

    private static string Lines(params string[] lines) => string.Join("\n", lines) + "\n";

    private static IReadOnlyList<VerifiedError> Attribute(string source, params CompilerError[] errors) => Attribute(source, null, errors);

    private static IReadOnlyList<VerifiedError> Attribute(string source, SourceFile? project, params CompilerError[] errors) =>
        new ErrorAttributor([new SourceFile(File, source)], project, Verifier.RuleNames(Mapping)).Attribute(errors);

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
