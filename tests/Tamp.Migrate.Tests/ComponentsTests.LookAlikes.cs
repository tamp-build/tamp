using Tamp.Migrate.Report;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// #311: what has the name of something of NUKE's and is the build's own, or .NET's, is neither rewritten nor marked; what is
/// NUKE's still is; and what a marker says about a name is true.
/// </summary>
public sealed partial class ComponentsTests
{
    private const string Collections = "using System.Collections.Generic;\nusing Nuke.Common.Utilities.Collections;\n";

    // ------------------------------------------------------------------ the build's own, and .NET's

    [Theory]
    // Members of a solution, and of a repository.
    [InlineData("", "var c = new Cat(); Console.WriteLine(c.AllProjects.Length + c.GetProject(\"x\") + c.Tags + c.Head);", "    class Cat { public string[] AllProjects = new string[0]; public string Tags, Head; public string GetProject(string s) => s; }\n")]

    // NUKE's extension methods.
    [InlineData(Collections, "System.Threading.Tasks.Parallel.ForEach(new[] { 1 }, x => Console.WriteLine(x));", "")]
    [InlineData(Collections, "global::System.Threading.Tasks.Parallel.ForEach(new[] { 1 }, x => Console.WriteLine(x));", "")]
    [InlineData(Collections, "ForEach(new[] { \"a\" }, x => Console.WriteLine(x)); new Steps().ForEach(x => Console.WriteLine(x));", "    static void ForEach(string[] xs, Action<string> a) { foreach (var x in xs) a(x); }\n    class Steps { public void ForEach(Action<int> a) => a(1); }\n")]
    // Its file helpers, and its tools.
    [InlineData("using Nuke.Common.IO;\n", "DeleteDirectory(\"a\"); new Fs().CreateOrCleanDirectory(); new Fs().DeleteDirectory();", "    static void DeleteDirectory(string s) { }\n    class Fs { public void CreateOrCleanDirectory() { } public void DeleteDirectory() { } }\n")]
    [InlineData("using static Nuke.Common.Tools.DotNet.DotNetTasks;\n", "new Outer().Inner.DotNetBuild(\"a\"); DotNetEverything();", "    class In { public void DotNetBuild(string s) { } }\n    class Outer { public In Inner = new In(); }\n    static void DotNetEverything() { }\n")]
    public void What_The_Build_Or_Dotnet_Declares_Is_Left_Alone(string usings, string statement, string members)
    {
        var (output, report) = Checked(InTarget(usings, statement, members));
        Assert.Contains(statement, output, StringComparison.Ordinal);
        Assert.Contains(members, output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Markers, m => m.RuleId != "boilerplate.usings");
    }

    /// <summary>Rules that apply only in a build that uses NUKE's class of the member.</summary>
    [Theory]
    [InlineData("Console.WriteLine(Current.JobId + Current.ServerUrl + Make().EventPath);")]
    [InlineData("var js = new List<Job>(); Console.WriteLine(js.First().JobId + js[0].JobId + js.Select(x => x.JobId).Count());")]
    [InlineData("var j = Make(); if (j is { JobId: \"x\" }) Console.WriteLine(j?.JobId);")]
    [InlineData("var t = T(); Console.WriteLine(t.Item2.CompileSettings + t.Item2.PackagesDirectory);")]
    [InlineData("Console.WriteLine(new[] { Make() }.First().CompileSettings + new[] { Make() }.Where(j => j != null).First().PackagesDirectory);")]
    public void So_Is_A_Member_Beside_Nukes_Class_Of_That_Member(string statement)
    {
        const string Members = "    static object Host => GitHubActions.Instance;\n    class Job { public string JobId, CompileSettings, PackagesDirectory; public Uri ServerUrl => null; public string EventPath { get; set; } }\n"
            + "    readonly Job Current = new Job();\n    static Job Make() => new Job();\n    static (int, Job) T() => (1, new Job());\n";
        var source = InTarget("using System.Collections.Generic;\nusing Nuke.Common.CI.GitHubActions;\nusing Nuke.Components;\n", statement, Members).Replace(": NukeBuild", ": NukeBuild, ICompile, IPack", StringComparison.Ordinal);
        var (output, report) = Checked(source);
        Assert.Contains(statement, output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Markers, m => m.RuleId is "injection.ci-host-members" or "components.members");
    }

    private const string OwnForEach = "static class X\n{\n    public static void ForEach<T>(this System.Collections.Generic.IEnumerable<T> xs, Action<T> a) { foreach (var x in xs) a(x); }\n}\n";
    private const string EachWritten = "new[] { \"a\" }.ForEach(x => Console.WriteLine(x));";

    [Fact]
    public void The_Builds_Own_Extension_Method_Is_Left_Alone()
    {
        var (output, report) = Checked(InTarget(Collections, EachWritten) + OwnForEach);
        Assert.Contains(EachWritten, output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Markers, m => m.RuleId != "boilerplate.usings");
    }

    /// <summary>C# takes the nearest: NUKE's, imported in the namespace of the call, goes before the build's own outside of it.</summary>
    [Theory]
    [InlineData("namespace N\n{\n    USING    BUILD\n}\n", true)]
    [InlineData("namespace N\n{\n    USING    namespace A.B { BUILD }\n}\n", true)]
    [InlineData("namespace N.M\n{\n    USING    BUILD\n}\nnamespace N { OWN }\n", true)]
    [InlineData("namespace N\n{\n    USING    BUILD\n    OWN}\n", false)]
    [InlineData("namespace N\n{\n    USING    namespace A.B { BUILD }\n}\nnamespace N.A { OWN }\n", false)]
    public void Nukes_Extension_Method_Imported_Nearer_Is_Marked(string shape, bool marked)
    {
        var own = shape.Contains("OWN", StringComparison.Ordinal);
        var source = "using System;\nusing Nuke.Common;\n" + (own ? "" : OwnForEach)
            + shape.Replace("USING", "using Nuke.Common.Utilities.Collections;\n", StringComparison.Ordinal).Replace("OWN", OwnForEach, StringComparison.Ordinal)
                .Replace("BUILD", $"class Build : NukeBuild\n{{\n    public static int Main() => Execute<Build>(x => x.A);\n    Target A => _ => _.Executes(() =>\n    {{\n        {EachWritten}\n    }});\n}}\n", StringComparison.Ordinal);
        var (_, report) = Checked(source);
        Assert.Equal(marked, report.Markers.Any(m => m.RuleId == "boilerplate.for-each"));
    }

    [Fact]
    public void The_Builds_Own_CI_Attribute_And_When_Are_Left_Alone()
    {
        var (output, report) = Checked("using System;\nusing Nuke.Common;\n\nclass CIAttribute : Attribute { }\nstatic class X\n{\n    public static ITargetDefinition When(this ITargetDefinition d, bool c, Func<ITargetDefinition, ITargetDefinition> f) => c ? f(d) : d;\n}\n\n"
            + "class Build : NukeBuild\n{\n    public static int Main() => Execute<Build>(x => x.A);\n    [CI] readonly string Mine = \"x\";\n    Target A => _ => _.When(true, d => d.Description(\"x\")).Executes(() => { });\n}\n");
        Assert.Contains("    [CI] readonly string Mine = \"x\";\n", output, StringComparison.Ordinal);
        Assert.Contains(".When(true, d => d.Description(\"x\"))", output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Markers, m => m.RuleId is "injection.ci-host" or "target_dsl.when");
    }

    [Theory]
    [InlineData("using Nuke.Common.CI.GitHubActions;\n", "Console.WriteLine(GitHubActions.Instance.ServerUrl);", "", "injection.ci-host-members")]
    [InlineData("using Nuke.Common.CI.GitHubActions;\n", "var g = GitHubActions.Instance; Console.WriteLine(g.EventPath);", "", "injection.ci-host-members")]
    [InlineData(Collections, EachWritten, "", "boilerplate.for-each")]
    [InlineData(Collections, "Foo().ForEach(x => Console.WriteLine(x));", "    static IEnumerable<string> Foo() => new string[0];\n", "boilerplate.for-each")]
    [InlineData("using Nuke.Common.Git;\n", "Console.WriteLine(Repo.Tags);", "    [GitRepository] readonly GitRepository Repo;\n", "injection.git-repository-members")]
    public void Nukes_Is_Still_Marked(string usings, string statement, string members, string rule)
    {
        var (output, _) = Checked(InTarget(usings, statement, members));
        HasMarker(output, rule);
    }

    // ------------------------------------------------------------------ names written in full

    [Theory]
    [InlineData("Nuke.Common.Tools.DotNet.DotNetTasks.DotNetBuild(s => s.SetProjectFile(\"x\"));", "ProcessRunner.Run(DotNet.Build(s => s.SetProject(\"x\")));")]
    [InlineData("Console.WriteLine(Nuke.Common.NukeBuild.RootDirectory);", "Console.WriteLine(TampBuild.RootDirectory);")]
    [InlineData("Console.WriteLine(nameof(Nuke.Common.NukeBuild.RootDirectory));", "Console.WriteLine(nameof(TampBuild.RootDirectory));")]
    [InlineData("Console.WriteLine(typeof(Nuke.Common.NukeBuild).Name);", "Console.WriteLine(typeof(Tamp.TampBuild).Name);")]
    public void A_Name_In_Full_That_The_Mapping_Has_Is_Converted(string statement, string expected)
    {
        var (output, report) = Converted(InTarget("using Nuke.Common.Tools.DotNet;\n", statement));
        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.Empty(report.Markers);
    }

    [Theory]
    [InlineData("", "Nuke.Common.Tools.DotNet.DotNetTasks.DotNetBuild(s => s.SetProjectFile(\"x\"));", "in Tamp it is DotNet.Build")]
    [InlineData("using NC = Nuke.Common;\n", "NC.Tools.DotNet.DotNetTasks.DotNetTest(s => s);", "in Tamp it is DotNet.Test")]
    [InlineData("", "Console.WriteLine(Nuke.Common.NukeBuild.Verbosity);", "NUKE's build class had this member and Tamp's doesn't")]
    public void A_Name_In_Full_That_Is_Not_Converted_Says_What_It_Is_In_Tamp(string usings, string statement, string text)
    {
        var (output, report) = Checked(InTarget(usings, statement));
        Assert.Contains(report.Markers, m => m.Marker!.Contains(text, StringComparison.Ordinal));
        Assert.DoesNotContain("no Tamp counterpart that the mapping knows", output, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the build class as a type

    [Theory]
    [InlineData("static string N<T>() where T : NukeBuild => typeof(T).Name;", "static string N<T>() where T : TampBuild => typeof(T).Name;")]
    [InlineData("static string P(NukeBuild b) => nameof(NukeBuild) + typeof(NukeBuild).Name;", "static string P(TampBuild b) => nameof(TampBuild) + typeof(TampBuild).Name;")]
    [InlineData("static NukeBuild C(object o) => o is NukeBuild ? (NukeBuild) o : null;", "static TampBuild C(object o) => o is TampBuild ? (TampBuild) o : null;")]
    public void NukeBuild_As_A_Type_Is_TampBuild(string member, string expected)
    {
        var (output, report) = Converted(InTarget("", "", "    " + member + "\n"));
        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.Empty(report.Markers);
    }

    [Fact]
    public void An_Execute_Wrapper_Of_The_Build_Leaves_No_Unflagged_Error()
    {
        const string Expression = "System.Linq.Expressions.Expression<Func<T, Target>>[]";
        var (output, _) = Checked($"using System;\nusing Nuke.Common;\n\nclass Build : NukeBuild\n{{\n    public static int Main() => Execute<Build>(x => x.A);\n"
            + $"    static new int Execute<T>(params {Expression} f) where T : NukeBuild, new() => NukeBuild.Execute<T>(f);\n    Target A => _ => _.Executes(() => {{ }});\n}}\n");
        Assert.Contains("where T : TampBuild, new()", output, StringComparison.Ordinal);
        MarkerIsAbove(output, "boilerplate.entrypoint-default", "static new int Execute<T>(");
    }

    // ------------------------------------------------------------------ a component by an alias

    [Theory]
    [InlineData("ICompile", "Compile", "NukeBuild, ICompile", ".DependsOn(nameof(Cp.Compile))", false)]
    [InlineData("IPublish", "Publish", "NukeBuild", "DependsOn<Cp>(...) names a target of Cp (Nuke.Components.IPublish)", true)]
    public void A_Component_Target_By_An_Alias_Is_The_Components(string component, string target, string bases, string expected, bool marked)
    {
        var (output, report) = Checked($"using Nuke.Common;\nusing Nuke.Components;\nusing Cp = Nuke.Components.{component};\n\nclass Build : {bases}\n{{\n    public static int Main() => Execute<Build>(x => x.B);\n    Target B => _ => _.DependsOn<Cp>(x => x.{target}).Executes(() => {{ }});\n}}\n");
        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.Equal(marked, report.Markers.Any(m => m.RuleId == "target_dsl.component-target"));
        Assert.DoesNotContain("is not a component Tamp ships", output, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ comments, and a build that is already Tamp's

    [Theory]
    [InlineData("[Solution(/* one */ GenerateProjects = /* two */ true /* three */)] readonly Solution S;", new[] { "/* one */", "/* two */", "/* three */" })]
    [InlineData("[Solution(\"R.sln\", // the file\n        GenerateProjects = true // why\n        )] readonly Solution S;", new[] { "// the file", "// why" })]
    [InlineData("[Parameter(\"Key\" /* from the vault */)] [Secret] readonly string S;", new[] { "/* from the vault */" })]
    [InlineData("[Parameter(/* a */ \"Key\"), /* b */ Secret] readonly string S;", new[] { "/* a */", "/* b */" })]
    [InlineData("[PathExecutable(/* c */ \"git\")] readonly Tool S;", new[] { "/* c */" })]
    public void A_Comment_In_What_Goes_From_An_Attribute_Is_Kept(string member, string[] comments)
    {
        var (output, _) = Checked(InTarget("using Nuke.Common.ProjectModel;\nusing Nuke.Common.Tooling;\n", "", "    // before\n    " + member + "\n"));
        foreach (var comment in comments.Prepend("// before"))
            Assert.True(output.Split(comment).Length == 2, $"{comment} is not in the output once:\n{output}");
    }

    [Fact]
    public void A_Finished_Build_With_A_Redeclared_Target_Is_Marked()
    {
        const string Ours = "using Tamp;\n\npublic interface IZip\n{\n    Target Zip => _ => _.Executes(() => { });\n}\n\npublic interface IBetterZip : IZip\n{\n    new Target Zip => _ => _.Executes(() => { });\n}\n\n"
            + "public class Build : TampBuild, IBetterZip\n{\n    public static int Main(string[] args) => Execute<Build>(args);\n}\n";
        var (output, report) = Checked(Ours);
        Assert.Equal("target_dsl.redeclared-target", Assert.Single(report.Markers).RuleId);
        Assert.Equal(Ours, WithoutMarkers(output));

        // As the marker says to write it, there is nothing to say.
        var done = Ours.Replace("    new Target Zip", "    Target IZip.Zip", StringComparison.Ordinal);
        Assert.Equal(done, Checked(done).Output);
    }
}
