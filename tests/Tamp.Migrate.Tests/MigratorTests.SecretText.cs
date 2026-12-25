using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

// What is left of a string that became a Secret (#375): the uses that compile without its value, and the values in NUKE's files.
public sealed partial class MigratorTests
{
    private const string TokenField = "    [Parameter] [Secret] readonly string Token;\n    [Parameter] [Secret] readonly string Other;\n    static string S(string s) => s;\n    static T G<T>(T x) => x;\n    static void Show(object x) { }\n";

    private static List<MigrationSite> TokenUses(string body) =>
        Secrets(TokenField + $"    object M()\n    {{\n        {body}\n        return null;\n    }}\n").Report.Sites.Where(s => s.RuleId == SecretUse).ToList();

    // Each was run (#375): NUKE gives the value, and the migrated build compiles and gives `<Secret:Token>`, or false.
    [Theory]
    [InlineData("var s = $\"{Token}\";")]
    [InlineData("var s = $\"a{this.Token,3}b\";")]
    [InlineData("var s = \"a\" + Token;")]
    [InlineData("var s = Token + \"a\";")]
    [InlineData("var s = \"a\"; s += Token;")]
    [InlineData("var s = Token.ToString();")]
    [InlineData("var s = Token?.ToString();")]
    [InlineData("Show(Token);")]
    [InlineData("Show((Token));")]
    [InlineData("Show(Token!);")]
    [InlineData("Console.WriteLine(Token);")]
    [InlineData("var s = string.Format(\"{0}\", Token);")]
    [InlineData("var s = string.Concat(\"a\", Token);")]
    [InlineData("var s = string.Join(\",\", \"a\", Token);")]
    [InlineData("var b = Token.Equals(\"x\");")]
    [InlineData("var b = Equals(Token, \"x\");")]
    [InlineData("var h = Token.GetHashCode();")]
    [InlineData("var b = Token is string;")]
    [InlineData("var s = Token ?? throw new Exception();")]
    [InlineData("var b = Token != null && \"x\" == (object)Token;")]
    [InlineData("var t = (1, Token);")]
    [InlineData("(int, object) t = (1, Token);")]
    [InlineData("var s = \"a\" + (Token);")]
    [InlineData("var s = \"a\" + Token!;")]
    [InlineData("var f = () => Token;")]
    [InlineData("var s = Token;")]
    [InlineData("object s = Token;")]
    [InlineData("var s = (object)Token;")]
    [InlineData("var s = new object[] { \"a\", Token };")]
    [InlineData("var s = new[] { Token };")]
    [InlineData("var s = new List<object> { Token };")]
    [InlineData("var s = new Dictionary<string, object> { [\"a\"] = Token };")]
    [InlineData("var s = new { Token };")]
    [InlineData("var s = (1, Token).Item2;")]
    [InlineData("var s = G(Token);")]
    [InlineData("object s = Token ?? (object)\"none\";")]
    [InlineData("Show(Token != null ? Token : \"none\");")]
    [InlineData("Func<object> f = () => Token;")]
    [InlineData("return Token;")]
    public void A_Use_Of_A_String_That_Compiles_Without_Its_Value_Is_Marked(string use)
    {
        var marker = Assert.Single(TokenUses(use)).Marker!;
        Assert.StartsWith("Token: A Secret now. This compiles, and gets the Secret (<Secret:..> as text), not its value.", marker, StringComparison.Ordinal);
        Assert.Contains("Write .Reveal() where the value is needed, and leave it as it is where it is printed or logged.", marker, StringComparison.Ordinal);
    }

    // Compile errors, which the marker on the field is for; and what gives the same as before.
    [Theory]
    [InlineData("var n = Token.Length;")]
    [InlineData("var s = Token.Trim();")]
    [InlineData("var c = Token[0];")]
    [InlineData("S(Token);")]
    [InlineData("S(s: Token);")]
    [InlineData("var b = Token == \"x\";")]
    [InlineData("var b = string.IsNullOrEmpty(Token);")]
    [InlineData("string s = Token;")]
    [InlineData("var s = (string)Token;")]
    [InlineData("var s = Token as string;")]
    [InlineData("var s = new[] { \"a\", Token };")]
    [InlineData("var s = new List<string> { Token };")]
    [InlineData("var s = Token ?? \"none\";")]
    [InlineData("var s = Token + Other;")]
    [InlineData("(int, string) t = (1, Token);")]
    [InlineData("Func<string> f = () => Token;")]
    [InlineData("var s = Token != null ? Token : \"none\";")]
    [InlineData("var b = Token == null;")]
    [InlineData("var b = Token is not null;")]
    [InlineData("var s = nameof(Token);")]
    [InlineData("foreach (var c in Token) { }")]
    public void Any_Other_Use_Of_A_String_Is_Not(string use) => Assert.Empty(TokenUses(use));

    [Fact]
    public void Nor_Is_A_Call_That_Takes_A_Secret() =>
        Assert.DoesNotContain(Run(NukeHeader + "    [Parameter] [Secret] readonly string Token;\n    Target X => _ => _.Executes(() => DotNetNuGetPush(s => s.SetApiKey(Token).SetTargetPath(\"a.nupkg\")));\n}\n").Report.Sites, s => s.RuleId == SecretUse);

    [Fact]
    public void Two_Secrets_Compared_Are_Both_Marked() =>
        Assert.Equal(["Other", "Token"], TokenUses("var b = Token == Other;").Select(s => s.Marker!.Split(':')[0]).Order(StringComparer.Ordinal));

    [Theory]
    [InlineData("using Serilog;\n", 1)]
    [InlineData("", 0)]
    public void A_Logged_One_Is_Marked(string usings, int marked) =>
        Assert.Equal(marked, Run(usings + NukeHeader + "    [Parameter] [Secret] readonly string Token;\n    void M() { Log.Information(\"{Token}\", Token); }\n}\n").Report.Sites.Count(s => s.RuleId == SecretUse));

    [Fact]
    public void One_Statement_Has_One_Marker_However_Often_It_Uses_It()
    {
        var (output, _) = Secrets(TokenField + "    void M()\n    {\n        Show($\"{Token} {Token}\" + Token);\n        Show($\"{Token} {Other}\");\n    }\n");
        Assert.Equal(3, output.Split("TAMP-MIGRATE(injection.secret-use)").Length - 1); // Token; then Token and Other
        Assert.Equal(output, Run(output).Output);
    }

    private const string InFile = "which Tamp doesn't read: put the secret itself, not the encrypted text, in the variable";
    private const string Cipher = "v1:not-a-real-one";

    private static MigrationResult WithParameterFiles(string member, params (string Path, string Text)[] files)
    {
        var all = files.ToDictionary(f => f.Path, f => f.Text);
        return new NukeMigrator(Mapping) { RootMarks = [".nuke", ".git"] }.Migrate([new SourceFile("build/Build.cs", NukeHeader + member + "}\n")], all.Keys, all.GetValueOrDefault);
    }

    private static string FieldMarker(MigrationResult result) => Assert.Single(result.Report.Sites, s => s.RuleId == "injection.secret").Marker!;

    [Theory]
    [InlineData("    [Parameter] [Secret] readonly string ApiToken;\n", "ApiToken", "API_TOKEN")]
    [InlineData("    [Parameter] [Secret] readonly int ApiToken;\n", "ApiToken", "API_TOKEN")]
    [InlineData("    [Parameter(Name = \"Feed\")] [Secret] readonly string ApiToken;\n", "Feed", "API_TOKEN")]
    [InlineData("    [Parameter(Name = \"my-feed\")] [Secret] readonly string ApiToken;\n", "my-feed", "API_TOKEN")]
    public void A_Secrets_Marker_Says_That_Its_Value_In_NUKEs_File_Is_Not_Read(string member, string key, string variable)
    {
        var result = WithParameterFiles(member, (".nuke/parameters.json", $"{{ \"{key}\": \"{Cipher}\", }}"));

        Assert.Contains($".nuke/parameters.json has a value for ApiToken, {InFile} {variable} or in the OS keychain (service tamp, account {variable}).", FieldMarker(result), StringComparison.Ordinal);
        Assert.Contains(".nuke/parameters.json has a value for ApiToken", result.Report.ToMarkdown(), StringComparison.Ordinal);
        // The value itself is in nothing that the tool writes.
        Assert.DoesNotContain("not-a-real-one", result.Files[0].Text + result.Report.ToMarkdown() + result.Report.ToJson() + string.Concat(result.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void The_Files_Of_Profiles_Count_Too()
    {
        var marker = FieldMarker(WithParameterFiles("    [Parameter] [Secret] readonly string Token;\n",
            (".nuke/parameters.json", $"{{ \"Token\": \"{Cipher}\" }}"), (".nuke/parameters.dev.json", $"{{ \"Token\": \"{Cipher}\" }}"), (".nuke/parameters.ci.json", "{}")));
        Assert.Contains(".nuke/parameters.dev.json and .nuke/parameters.json have a value for Token", marker, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Prefix_Is_Part_Of_The_Name_In_The_File()
    {
        const string source = "using Nuke.Common;\n[ParameterPrefix(\"My\")]\nclass Build : NukeBuild\n{\n    [Parameter] [Secret] readonly string Token;\n}\n";
        var files = new Dictionary<string, string> { [".nuke/parameters.json"] = $"{{ \"MyToken\": \"{Cipher}\" }}" };
        Assert.Contains("has a value for Token", FieldMarker(new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", source)], files.Keys, files.GetValueOrDefault)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "Other": "x" }""")]
    [InlineData("""{ "token": "x" }""")] // NUKE looks for the exact name
    [InlineData("""{ "Token": null }""")]
    [InlineData("""["Token"]""")]
    [InlineData("{")]
    public void A_File_Without_It_Is_Not_Mentioned(string text) =>
        Assert.DoesNotContain("parameters.json", FieldMarker(WithParameterFiles("    [Parameter] [Secret] readonly string Token;\n", (".nuke/parameters.json", text))), StringComparison.Ordinal);
}
