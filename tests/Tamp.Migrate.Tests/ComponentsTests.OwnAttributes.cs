using Microsoft.CodeAnalysis;
using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Tamp.Migrate.Verify;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// #346: the build's own attributes that extend one of NUKE's, which Tamp's can't be extended like; and members of a type from
/// another package, which have a name that one of NUKE's has too.
/// </summary>
public sealed partial class ComponentsTests
{
    private const string OwnRule = "injection.own-attribute";
    private const string Injection = "using System.Reflection;\nusing Nuke.Common.Git;\nusing Nuke.Common.ProjectModel;\nusing Nuke.Common.Tooling;\nusing Nuke.Common.ValueInjection;\n";
    private const string GetValue = "public override object GetValue(MemberInfo member, object instance) => ";

    private static string WithOwn(string classes, string members, string statement = "") => InTarget(Injection, statement, $"    {members}\n") + "\n" + classes + "\n";

    // The errors of the output as `--verify` sees them, with the marker each is tied to.
    private static IReadOnlyList<VerifiedError> Verified(string output) =>
        new ErrorAttributor([new SourceFile("Build.cs", output)], null, Verifier.RuleNames(Mapping)).Attribute(
            Compilation(NullableContextOptions.Disable, output).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d =>
            {
                var at = d.Location.GetLineSpan();
                return new CompilerError("Build.cs", at.StartLinePosition.Line + 1, at.StartLinePosition.Character + 1, at.EndLinePosition.Line + 1, at.EndLinePosition.Character + 1, d.Id, d.GetMessage(null));
            }).ToList());

    // ------------------------------------------------------------------ one that adds nothing is written out

    [Theory]
    [InlineData("class FeedAttribute : ParameterAttribute { }", "[Feed] readonly string Url;", "[Parameter] readonly string Url;")]
    [InlineData("class FeedAttribute : ParameterAttribute\n{\n    public FeedAttribute() : base(\"The feed\") { }\n}", "[Feed] readonly string Feed;", "[Parameter(\"The feed\")] readonly string Feed;")]
    [InlineData("[AttributeUsage(AttributeTargets.Field)]\nsealed class FeedAttribute() : ParameterAttribute(\"The feed\");", "[Feed] readonly string Url;", "[Parameter(\"The feed\")] readonly string Url;")]
    [InlineData("class FeedAttribute : ParameterAttribute\n{\n    public FeedAttribute(int order, string text = null) : base(text) { }\n}", "[Feed(text: \"T\", order: 1)] readonly string Url; [Feed(2)] readonly string Other;", "[Parameter(\"T\")] readonly string Url; [Parameter] readonly string Other;")]
    [InlineData("class AAttribute : ParameterAttribute\n{\n    public AAttribute(string text) : base(text) { }\n}\nclass BAttribute : AAttribute\n{\n    public BAttribute() : base(\"b\") { }\n}", "[A(\"a\")] readonly string One; [B] readonly string Two;", "[Parameter(\"a\")] readonly string One; [Parameter(\"b\")] readonly string Two;")]
    [InlineData("namespace Acme { class FeedAttribute : Nuke.Common.ParameterAttribute { } }", "[Acme.Feed] readonly string Url;", "[Parameter] readonly string Url;")]
    [InlineData("class MainAttribute : SolutionAttribute\n{\n    public MainAttribute() : base(\"Main.sln\") { }\n}", "[Main] readonly Solution S;", "[Solution(\"Main.sln\")] readonly Solution S;")]
    public void An_Own_Attribute_That_Adds_Nothing_Is_Written_Out_And_Goes(string classes, string members, string expected)
    {
        var (output, report) = Converted(WithOwn(classes, members).Replace("using Nuke.Common.ValueInjection;\n", "", StringComparison.Ordinal));

        foreach (var member in expected.Split("; "))
            Assert.Contains(member.TrimEnd(';') + ";", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Attribute :", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Attribute()", output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Markers, m => m.RuleId == OwnRule);
    }

    /// <summary>What it stands for then goes the way of any other: with a marker where that has one.</summary>
    [Theory]
    [InlineData("class HushAttribute : SecretAttribute { }", "[Parameter] [Hush] readonly string Token;", "", "[Secret] readonly Secret Token;")]
    [InlineData("class RepoAttribute : GitRepositoryAttribute { }", "[Repo] readonly GitRepository R;", "", "[GitRepository] readonly GitRepository R;")]
    [InlineData("class GitExeAttribute : PathVariableAttribute\n{\n    public GitExeAttribute() : base(\"git\") { }\n}", "[GitExe] readonly Tool Git;", "Git(\"status\");", "[FromPath(\"git\")] readonly Tool Git;")]
    [InlineData("class RgAttribute : NuGetPackageAttribute\n{\n    public RgAttribute() : base(\"ReportGenerator\", \"ReportGenerator.dll\") { }\n}", "[Rg] readonly Tool Rg;", "Rg(\"x\");", "[NuGetPackage(\"ReportGenerator\", \"ReportGenerator.dll\")] readonly Tool Rg;")]
    public void What_An_Own_Attribute_Stood_For_Is_Migrated_Like_Any_Other(string classes, string members, string statement, string expected)
    {
        var (output, report) = Run(WithOwn(classes, members, statement));

        AssertStable(output);
        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Markers, m => m.RuleId == OwnRule);
        Assert.All(Verified(output), e => Assert.True(e.FlaggedBy is not null, $"{e}\n{output}"));
    }

    [Fact]
    public void An_Own_Attribute_In_A_File_Of_Its_Own_Goes_And_Its_Namespace_Stays()
    {
        const string Own = "using Nuke.Common;\n\nnamespace Acme;\n\npublic class FeedAttribute : ParameterAttribute { }\n";
        var result = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", "using Acme;\n" + WithOwn("", "[Feed] readonly string Url;")), new SourceFile("build/FeedAttribute.cs", Own)]);
        var texts = result.Files.Select(f => f.Text).ToArray();

        Assert.Contains("[Parameter] readonly string Url;", texts[0], StringComparison.Ordinal);
        Assert.Contains("namespace Acme;", texts[1], StringComparison.Ordinal);
        Assert.DoesNotContain("class", texts[1], StringComparison.Ordinal);
        Assert.Empty(Compilation(NullableContextOptions.Disable, texts).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error && !IsFlagged(d)));
    }

    /// <summary>Nothing else in the file changes, so what was written out is all that says it did.</summary>
    [Fact]
    public void A_File_In_Which_Only_The_Attribute_Changes_Is_Changed()
    {
        var result = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", "global using Nuke.Common;\n\npartial class Build : NukeBuild\n{\n    public static int Main() => Execute<Build>(x => x.A);\n    Target A => _ => _;\n}\n\nclass FeedAttribute : ParameterAttribute { }\n"),
            new SourceFile("build/Build.Feeds.cs", "partial class Build\r\n{\r\n    [Feed] // ours\r\n    readonly string Url;\r\n}\r\n")]);

        Assert.Equal("partial class Build\r\n{\r\n    [Parameter] // ours\r\n    readonly string Url;\r\n}\r\n", result.Files[1].Text);
        Assert.Contains("build/Build.Feeds.cs", result.Report.ChangedFiles);
        Assert.Empty(result.Report.Markers);
    }

    /// <summary>What the one it extends changes would be lost without a word.</summary>
    [Fact]
    public void One_That_Extends_Another_Of_The_Builds_That_Stays_Is_Not_Written_Out()
    {
        var (output, _) = Run(WithOwn("class AAttribute : ParameterAttribute\n{\n    public AAttribute() { Name = \"a\"; }\n}\nclass BAttribute : AAttribute { }\nclass CAttribute : BAttribute { }", "[C] readonly string Url;"));

        foreach (var name in new[] { "AAttribute", "BAttribute", "CAttribute", "[C]" }) HasMarker(output, OwnRule, name + ":");
        Assert.DoesNotContain("[Parameter] readonly", output, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ any other is marked

    [Theory]
    // It changes what NUKE asks an attribute for, or has something of its own.
    [InlineData("class FeedAttribute : ParameterAttribute\n{\n    " + GetValue + "base.GetValue(member, instance) ?? \"x\";\n}", "[Feed] readonly string Url;", "")]
    [InlineData("class FeedAttribute : ParameterAttribute\n{\n    public FeedAttribute(string n) { Name = \"acme-\" + n; }\n}", "[Feed(\"x\")] readonly string Url;", "")]
    [InlineData("class FeedAttribute : ParameterAttribute\n{\n    public override string Description => \"d \" + this.Name;\n    public override bool List => false;\n}", "[Feed(Name = \"x\")] readonly string Url;", "")]
    [InlineData("class FeedAttribute : ParameterAttribute\n{\n    public FeedAttribute(string text) : base(\"x \" + text) { }\n}", "[Feed(\"x\")] readonly string Url;", "")]
    [InlineData("class FeedAttribute : ParameterAttribute\n{\n    public string Group { get; set; }\n}", "[Feed(Group = \"g\")] readonly string Url;", "")]
    [InlineData("[AttributeUsage(AttributeTargets.Field)]\nclass FeedAttribute : SolutionAttribute\n{\n    " + GetValue + "null;\n}", "[Feed] readonly Solution S;", "")]
    [InlineData("class FeedAttribute : SecretAttribute\n{\n    public string Vault { get; set; }\n}", "[Parameter] [Feed(Vault = \"v\")] readonly string Url;", "")]
    [InlineData("class FeedAttribute : GitRepositoryAttribute\n{\n    " + GetValue + "null;\n}", "[Feed] readonly GitRepository R;", "")]
    [InlineData("class FeedAttribute : PathVariableAttribute\n{\n    " + GetValue + "base.GetValue(member, instance);\n}", "[Feed] readonly Tool Git;", "Git(\"status\");")]
    [InlineData("class FeedAttribute : NuGetPackageAttribute\n{\n    public FeedAttribute() : base(\"A\", \"a.dll\") { }\n    " + GetValue + "base.GetValue(member, instance);\n}", "[Feed] readonly Tool Rg;", "Rg(\"x\");")]
    // Tamp has nothing of the name.
    [InlineData("class FeedAttribute : ValueInjectionAttributeBase\n{\n    " + GetValue + "\"s\";\n}", "[Feed] readonly string Url;", "")]
    [InlineData("class FeedAttribute : RequiredAttribute { }", "[Parameter] [Feed] readonly string Url;", "")]
    // Through another one, and named as a type.
    [InlineData("abstract class AAttribute : ParameterAttribute\n{\n    " + GetValue + "\"a\";\n}\nclass FeedAttribute : AAttribute { }", "[Feed] readonly string Url;", "")]
    [InlineData("class FeedAttribute : ParameterAttribute { }", "[Feed] readonly string Url;", "Console.WriteLine(GetType().GetFields().Count(f => f.GetCustomAttribute<FeedAttribute>() != null));")]
    [InlineData("class FeedAttribute : ParameterAttribute { }\n/// <see cref=\"FeedAttribute\"/>\nclass Other { }", "[Feed] readonly string Url;", "")]
    // What a person wrote about it isn't thrown away.
    [InlineData("// Ours, for later.\nclass FeedAttribute : ParameterAttribute { }", "[Feed] readonly string Url;", "")]
    [InlineData("class FeedAttribute : ParameterAttribute { }", "[Feed] readonly string Url;\n#if NOPE\n    [Feed] readonly string Other;\n#endif", "")]
    public void Any_Other_Own_Attribute_Is_Marked_With_Its_Uses(string classes, string members, string statement)
    {
        var (output, report) = Run(WithOwn(classes, members, statement));

        AssertStable(output);
        HasMarker(output, OwnRule, "FeedAttribute: Extends an attribute of NUKE's");
        HasMarker(output, OwnRule, "[Feed]: The build's own attribute");
        foreach (var line in classes.Split('\n').Concat(statement.Split('\n')).Where(l => !l.StartsWith("Rg(", StringComparison.Ordinal) && !l.StartsWith("Git(", StringComparison.Ordinal)))
            Assert.Contains(line.Trim(), output, StringComparison.Ordinal);
        Assert.Contains(report.Markers, m => m.RuleId == OwnRule);
        var errors = Verified(output);
        Assert.Contains(errors, e => e.FlaggedBy?.RuleId == OwnRule);
        Assert.All(errors, e => Assert.True(e.FlaggedBy is not null, $"{e}\n{output}"));
    }

    /// <summary>The marker speaks for what comes from the base, in the class and at a use. An error of another kind there is on the list.</summary>
    [Fact]
    public void An_Error_That_Has_Nothing_To_Do_With_The_Base_Is_Not_Flagged()
    {
        var (output, _) = Run(WithOwn("class FeedAttribute : ParameterAttribute\n{\n    public FeedAttribute(string a) { Name = a; }\n    static int Bad() => NoSuch.Thing;\n    static string Worse(Type t) => t.Description;\n}",
            "[Feed(Gone.Text)] readonly string Url;", "Missing.Call();"));

        var unflagged = Verified(output).Where(e => e.FlaggedBy is null).Select(e => e.Message).ToList();

        Assert.Equal(4, unflagged.Count);
        foreach (var name in new[] { "NoSuch", "'Description'", "Gone", "Missing" }) Assert.Contains(unflagged, m => m.Contains(name, StringComparison.Ordinal));
    }

    [Theory]
    // No attribute of NUKE's is behind it.
    [InlineData("class ParameterAttribute : Attribute { }\nclass FeedAttribute : ParameterAttribute { }", "")]
    [InlineData("class FeedAttribute : Attribute { }", "")]
    [InlineData("class FeedAttribute : Acme.Thing.ParameterAttribute { }", "")]
    public void An_Attribute_That_Extends_None_Of_Nukes_Is_Left_Alone(string classes, string statement)
    {
        var (output, report) = Run(WithOwn(classes, "[Feed] readonly string Url;", statement));

        Assert.Contains(classes, output, StringComparison.Ordinal);
        Assert.Contains("[Feed] readonly string Url;", output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Markers, m => m.RuleId == OwnRule);
    }

    // ------------------------------------------------------------------ members of another package's types

    private const string Packages = "using Nuke.Common.Git;\nusing LibGit2Sharp;\n";
    private const string NukesRepository = "    [GitRepository] readonly GitRepository Repo;\n";

    /// <summary>Repository is LibGit2Sharp's, and NUKE has no type of the name.</summary>
    [Theory]
    [InlineData("Repository r = null; Console.WriteLine(r.Tags);")]
    [InlineData("Repository r = null; Console.WriteLine(r?.Head);")]
    [InlineData("var r = new Repository(\".\"); Console.WriteLine(r.Tags);")]
    [InlineData("Repository r = null; Console.WriteLine(r is { Head: null });")]
    [InlineData("LibGit2Sharp.IRepository r = null; Console.WriteLine(r.Tags);")]
    public void A_Member_Of_A_Type_From_Another_Package_Has_No_Marker(string statement)
    {
        var (output, report) = Run(InTarget(Packages, statement, NukesRepository));

        Assert.Contains(statement, output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Markers, m => m.RuleId == "injection.git-repository-members");
    }

    [Theory]
    [InlineData(Packages, "Console.WriteLine(Repo.Tags);")]
    [InlineData(Packages, "Console.WriteLine(Repo?.Head);")]
    [InlineData(Packages, "GitRepository r = Repo; Console.WriteLine(r.Tags);")]
    // Not known: nothing says what the call returns, or where the name can come from.
    [InlineData(Packages, "var r = Factory.Make(); Console.WriteLine(r.Tags);")]
    [InlineData("using Nuke.Common.Git;\n", "Repository r = null; Console.WriteLine(r.Tags);")]
    // Of a package that is made for NUKE, a type can derive from one of NUKE's.
    [InlineData("using Nuke.Common.Git;\nusing Acme.Nuke.Git;\n", "Repository r = null; Console.WriteLine(r.Tags);")]
    public void The_Same_Member_Of_Nukes_Type_Or_Of_One_Not_Known_Keeps_Its_Marker(string usings, string statement)
    {
        var (output, report) = Run(InTarget(usings, statement, NukesRepository));

        AssertStable(output);
        Assert.Contains(report.Markers, m => m.RuleId == "injection.git-repository-members");
    }
}
