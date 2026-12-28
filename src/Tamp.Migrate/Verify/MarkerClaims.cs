using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Rewriting;

namespace Tamp.Migrate.Verify;

/// <summary>Whether an error under a marker is one that the marker is about.</summary>
internal delegate bool Claim(ErrorSite at);

/// <summary>An error under a marker, and what there is to tell by whether it is the marker's.</summary>
/// <param name="Error">What the compiler said.</param>
/// <param name="Node">The code it underlines.</param>
/// <param name="Marker">The marker's text, on its own line, from after the rule id.</param>
/// <param name="BuildClasses">The names of the build's classes that are a Tamp (or still a NUKE) build.</param>
internal sealed record ErrorSite(CompilerError Error, SyntaxNode Node, string Marker, IReadOnlySet<string> BuildClasses)
{
    private static readonly Regex InQuotes = new("'(?<name>[^']+)'", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    /// <summary>The types and members the message names, in its order.</summary>
    public IReadOnlyList<string> Quoted { get; } = InQuotes.Matches(Error.Message).Select(m => m.Groups["name"].Value).ToList();

    /// <summary>The name the error is at.</summary>
    public SimpleNameSyntax? Name { get; } = Node switch
    {
        SimpleNameSyntax name => name,
        MemberBindingExpressionSyntax binding => binding.Name,
        _ => null,
    };

    /// <summary>The marker's text has this word.</summary>
    public bool Says(string word) => Regex.IsMatch(Marker, $@"(?<!\w){Regex.Escape(word)}(?!\w)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
}

/// <summary>
/// What each rule's marker claims of the statement or member it is above: the errors that the rule's own rewrite leaves
/// behind, and nothing else there (tamp-build/tamp#364). A marker that claims an error it doesn't speak of makes
/// <c>--verify</c> pass a build nobody was told is broken, so everything here names what it is for: the call, name, member
/// or attribute of the rule where it stands; an argument that Tamp's method takes in another form; a value whose type is
/// another one now. The rest of the statement, the arguments of the rule's own call included, belongs to nobody.
///
/// By the kind of the rule (<see cref="ByKind"/>), and for the rules whose rewrite leaves more than that, by its id
/// (<see cref="ById"/>). Each was found by migrating builds and compiling the result.
/// </summary>
internal static class MarkerClaims
{
    private const string Definition = "ITargetDefinition";

    // What NUKE's INukeBuild declared (8.1 to 10.1), which a `T` had from `where T : INukeBuild`.
    private static readonly IReadOnlyCollection<string> OfNukeBuild =
    [
        "AbortedTargets", "BuildAssemblyDirectory", "BuildAssemblyFile", "BuildProjectDirectory", "BuildProjectFile", "Continue", "ExecutionPlan", "ExitCode", "FailedTargets",
        "FinishedTargets", "Help", "Host", "InvokedTargets", "IsFailing", "IsFinished", "IsLocalBuild", "IsServerBuild", "IsSucceeding", "NoLogo", "Partition", "Plan", "ReportSummary",
        "RootDirectory", "RunningTargets", "ScheduledTargets", "SkippedTargets", "SucceededTargets", "TemporaryDirectory", "TryGetValue", "Verbosity",
    ];

    // The extension methods NUKE had for its Project.
    private static readonly IReadOnlyCollection<string> OfNukeProject =
    [
        "GetItemMetadata", "GetItemMetadataSingleOrDefault", "GetItems", "GetMSBuildProject", "GetOutputType", "GetPackageReferenceVersion", "GetProperty", "GetRuntimeIdentifiers", "GetTargetFrameworks", "HasPackageReference",
    ];

    // The parameters of NUKE's Copy, Move and CopyToDirectory, and of its delegate Tool.
    private static readonly IReadOnlyCollection<string> OfNukeCopy = ["target", "newPath", "policy", "excludeDirectory", "excludeFile", "createDirectories", "deleteRemainingFiles"];
    private static readonly IReadOnlyCollection<string> OfNukeTool = ["arguments", "workingDirectory", "environmentVariables", "timeout", "logOutput", "logInvocation", "logger", "exitHandler", "outputFilter"];

    private static readonly IReadOnlyCollection<string> ExistsPolicies = ["ExistsPolicy", "FileExistsPolicy", "DirectoryExistsPolicy"];

    // As both spell them, but for the case.
    private static readonly HashSet<string> Verbosities = new(StringComparer.OrdinalIgnoreCase) { "quiet", "minimal", "normal", "detailed", "diagnostic" };

    /// <summary>The claim of a rule, or a tool family, of the mapping. Null for any other id: such a marker has the names it starts with.</summary>
    public static Func<string, Claim?> For(MigrationMapping mapping)
    {
        var claims = new Dictionary<string, Claim>(StringComparer.Ordinal);
        var known = OfNuke(mapping);
        foreach (var rule in mapping.Rules)
        {
            var byKind = ByKind(rule, known);
            claims[rule.Id] = ById(rule, mapping) is { } more ? Any(byKind, more) : byKind;
        }
        foreach (var family in mapping.Tools) claims[family.Id] = Tool(family, mapping);
        return claims.GetValueOrDefault;
    }

    // ------------------------------------------------------------------ the rules

    // The rule's names, where the kind of the rule finds them.
    private static Claim ByKind(MappingRule rule, IReadOnlySet<string> known)
    {
        var names = new HashSet<string>(rule.Names, StringComparer.Ordinal);
        if (Verifier.Renamed(rule) is { } to) names.Add(to);
        return rule.MatchKind switch
        {
            "invocation" when rule.Receiver is { } receiver => CallOn(receiver, names),
            "invocation" or "generic_invocation" or "field_invocation" => Call(names, On(rule)),
            "identifier" or "type" or "type_constraint" or "base_type" => Any(Name(names), InFull(names)),
            "member" => Any(Member(names), Declared(names)),
            "member_access" => Member(names, On(rule)),
            // One that sets a property only NUKE's has stays; any other has no counterpart, and goes.
            "attribute" => Attribute(names, rule.Arguments, goes: rule.Tier != Tier.Auto && rule.Arguments.Count == 0 && rule.RewriteKind is null ? known : null),
            "using" => Any(InFullAsQuoted, NoOverload),
            _ => _ => false,
        };
    }

    // The type that NUKE's member or method was on, where it is one that Tamp has too.
    private static string[] On(MappingRule rule) => rule.Category == "target_dsl" ? [Definition]
        : rule.BuildNames is ["GitHubActions"] ? ["GitHubActions", "GitHubActionsHost"]
        : [.. rule.BuildNames];

    // What a rule's rewrite leaves besides its names.
    private static Claim? ById(MappingRule rule, MigrationMapping mapping) => rule.Id switch
    {
        // `Execute<Build>(x => x.Compile)`: Tamp's takes the command line.
        "boilerplate.entrypoint-default" => Any(Call(["Execute"]), Name(["NukeBuild"]), Argument(["Execute"], (_, to) => to == "string[]")),
        "boilerplate.configuration-class" => Any(Name(["Configuration"]), ValueOf("Configuration")),
        // `Configure<NpmInstallSettings>`: the delegate and what it configured.
        "boilerplate.configure-delegate" => TypeArgument("Configure", SettingsOf(mapping.Tools)),

        // `.ForEach(DeleteDirectory)`: what the marker says of a method given by name.
        "boilerplate.for-each" => MethodGroup(rule.Names, mapping.Rules.Where(r => r.Category == "paths" && r.MatchKind == "invocation").SelectMany(r => r.Names).ToHashSet(StringComparer.Ordinal)),

        "injection.attribute-arguments" or "injection.nuget-package" => null,
        // The accessor that the marker names; the field's type, where that was the generated class.
        "injection.solution-generated" => Any(TypeOfMemberWith("Solution"),
            at => Lacks(at, ["Solution"]) is { } member && at.Marker.Contains($".{member} from the solution;", StringComparison.Ordinal)),
        "injection.ci-host" or "injection.host" => Name(Hosts(mapping)),
        "injection.secret" => at => at.Error.Id == "CS0029" && at.Quoted is [_, "Tamp.Secret"] && at.Node.FirstAncestorOrSelf<EqualsValueClauseSyntax>() is { } set && Inner(set.Value) == Inner(at.Node),
        "injection.tool-invocation" => Any(Parameter(["Plan"], OfNukeTool), Argument(["Plan"], (_, to) => IsText(to)), OfType("CommandPlan")),
        "injection.solution-all-projects" or "injection.solution-get-project" or "injection.project" =>
            // "GetProject exists (by display name, ..)": NUKE's took a Guid too.
            Any(ValueOf("SolutionProject"), rule.Id == "injection.solution-get-project" ? Argument(rule.Names, (_, to) => IsText(to)) : null, at => at.Error.Id is "CS7036" or "CS1501" && at.Name is { } name && AfterDot(name) && OfNukeProject.Contains(name.Identifier.Text)),

        "paths.copy" or "paths.move" or "paths.copy-to-directory" when Called(rule) is { } copies =>
            Any(Within(copies, ExistsPolicies), Parameter(copies, OfNukeCopy), Argument(copies, (_, to) => to is "bool" or "Tamp.AbsolutePath", fromLambda: true),
                Argument(copies, (from, to) => to == "bool" && from is not null && ExistsPolicies.Contains(Simple(from)))),

        // `.DependsOn(((IPack)this).Push)`, `.DependsOn<IPack>()`: the argument that the marker quotes.
        "target_dsl.component-target" => Any(QuotedTarget(rule.Names), Argument(rule.Names, (from, _) => from is not null && from.Contains("Tamp.Target", StringComparison.Ordinal))),
        // One condition to a call: what follows is where Tamp's has its text.
        "target_dsl.only-when" => FurtherCondition(["OnlyWhen"]),
        "target_dsl.requires" => Any(FurtherCondition(["Requires"]), Argument(["Requires"], (_, to) => to is null or "bool" || to.StartsWith("System.Func<bool>", StringComparison.Ordinal))),
        "target_dsl.consumes" => Argument(["Consumes"], (_, to) => to is "Tamp.Resource" or "Tamp.ConsumeMode"),
        // `.WhenSkipped(DependencyBehavior.Skip)`: the name is only ever its argument.
        SaysItsArgument => Within(["WhenSkipped"], ArgumentsSaid),
        "target_dsl.partition-use" => at => Lacks(at, ["Partition"]) is not null,

        "components.interfaces" => InFullAsQuoted,
        "components.haz-members" => DeclaredAny,
        "components.target-override" => Any(DeclaredAny, Call(["Inherit"], [Definition])),
        "components.members" => Any(DeclaredAny, TypeOfHook, MemberSaid),
        "components.nuke-build-constraint" => at => Lacks(at, null) is { } member && OfNukeBuild.Contains(member) && IsTypeParameter(at.Node, at.Quoted[0]) && at.Says(at.Quoted[0]),
        _ => null,
    };

    /// <summary>The rule whose marker says what the argument of its call is, too, so that this has no marker of its own.</summary>
    internal const string SaysItsArgument = "target_dsl.unmapped";

    /// <summary>What that argument is.</summary>
    internal static readonly IReadOnlyCollection<string> ArgumentsSaid = ["DependencyBehavior"];

    // A call of a NUKE tool. Left as it was: its name, the class it is of, and the tool's own types. Converted: the setters
    // that the marker asks to confirm. A settings type: the setters Tamp's doesn't have, or has with other parameters.
    private static Claim Tool(ToolFamily family, MigrationMapping mapping)
    {
        var known = new HashSet<string>(family.Verbs.Keys, StringComparer.Ordinal) { family.NukeClass };
        var types = new HashSet<string>(StringComparer.Ordinal) { family.VerbPrefix + "Verbosity" };
        if (mapping.NukeNames.TryGetValue(family.NukeNamespace, out var names)) types.UnionWith(names.Types.Concat(names.Classes.Keys).Select(n => n.Split('`')[0]));
        var settings = SettingsOf([family]);

        // The verb of the marker's call is the first thing it says, mapped or not.
        bool IsIts(ErrorSite at, string name) => name == family.NukeClass || ((known.Contains(name) || name.StartsWith(family.VerbPrefix, StringComparison.Ordinal) || types.Contains(name)) && at.Says(name));

        return Any(
            at => at.Name is { } name && IsBare(name, at) && IsIts(at, name.Identifier.Text),
            at => at.Node.AncestorsAndSelf().Any(n => Dotted(n) is ["Nuke", ..] written && written.Any(part => IsIts(at, part))),
            at => at.Name is { } name && IsBare(name, at) && (types.Contains(name.Identifier.Text) || settings.Contains(name.Identifier.Text))
                && Calls(name).Any(c => CalledName(c) is { } called && IsIts(at, called.Identifier.Text)),
            at => Lacks(at, settings) is not null && at.Says(Simple(at.Quoted[0])),
            at => OnSettings(at, family),
            at => Confirmed(at, family));
    }

    // "Converted to DotNet.NuGetPush; confirm SetApiKey, SetVerbosity. Note: ..."
    private static readonly Regex Confirm = new(@"; confirm (?<names>\w+(, \w+)*)\.", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static bool Confirmed(ErrorSite at, ToolFamily family)
    {
        if (Confirm.Match(at.Marker) is not { Success: true } confirm) return false;
        var setters = confirm.Groups["names"].Value.Split(", ")
            .Select(n => family.Settings.TryGetValue(n, out var setting) ? setting.To ?? setting.Template?.Split('(')[0] : null).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return Differs(at, family, call => CalledName(call) is { } setter && setters.Contains(setter.Identifier.Text));
    }

    // "DotNetBuildSettings here was NUKE's settings type; it now names Tamp's, whose setters differ. Check each setter used on it"
    private static readonly Regex SettingsType = new(@"(?<type>\w+) here was NUKE's settings type", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static bool OnSettings(ErrorSite at, ToolFamily family) =>
        SettingsType.Match(at.Marker) is { Success: true } said && Differs(at, family, call => SettingsValue.IsSetterOn(call, said.Groups["type"].Value));

    // One of these setters doesn't take what it is given: another number of arguments (CS1501, CS7036, at its name), another name
    // for one (CS1739), or an argument itself of another type (CS1503, CS1660). Not what is wrong inside an argument.
    private static bool Differs(ErrorSite at, ToolFamily family, Func<InvocationExpressionSyntax, bool> isIts)
    {
        if (at.Name is { } name && IsCall(name)) return name.FirstAncestorOrSelf<InvocationExpressionSyntax>() is { } call && CalledName(call) == name && isIts(call);
        if (at.Error.Id == "CS1739") return at.Name is { Parent: NameColonSyntax { Parent: ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax named } } } && isIts(named);
        // `DotNetVerbosity.minimal`, which Tamp has as `Minimal`.
        var value = Lacks(at, [family.VerbPrefix + "Verbosity"]) is { } member && Verbosities.Contains(member) && at.Node.Parent is MemberAccessExpressionSyntax verbosity ? verbosity
            : Conversion(at) is not null ? at.Node : null;
        return value is not null && DirectArgument(value) is { Parent.Parent: InvocationExpressionSyntax given } && isIts(given);
    }

    // ------------------------------------------------------------------ names where they stand

    private static Claim Any(params Claim?[] claims) => at => claims.Any(c => c?.Invoke(at) == true);

    // The name of a call, whatever it is called on. `on`: the types that it is missing from, where the compiler names one.
    private static Claim Call(IReadOnlyCollection<string> names, params string[] on) => at =>
        at.Name is { } name && names.Contains(name.Identifier.Text) && IsCall(name) ? IsOn(at, on)
            // "'X' does not contain a definition for 'ForEach' and the best extension method overload ..": that one is at what it is called on.
            : at.Error.Id == "CS1929" && at.Node.Parent is MemberAccessExpressionSyntax { Name: var called } access && access.Expression == at.Node && names.Contains(called.Identifier.Text) && IsOn(at, on);

    // `Log.Information(..)`, `Serilog.Log.Information(..)`: from the first name to the last.
    private static Claim CallOn(string receiver, IReadOnlyCollection<string> names) => at =>
        at.Node.AncestorsAndSelf().TakeWhile(n => n is NameSyntax or MemberAccessExpressionSyntax).OfType<MemberAccessExpressionSyntax>()
            .Any(m => names.Contains(m.Name.Identifier.Text) && IsCall(m.Name) && Dotted(m) is [.., var of, _] && of == receiver);

    // A name by itself, or as a member of the build class.
    private static Claim Name(IReadOnlyCollection<string> names) => at => at.Name is { } name && names.Contains(name.Identifier.Text) && IsBare(name, at) && !IsOfItsValue(at);

    // The name is there, and what it stands for isn't of the type that is wanted: another matter than the name.
    private static bool IsOfItsValue(ErrorSite at) => at.Error.Id is "CS0019" or "CS0029" or "CS0030" or "CS0266" or "CS1503" or "CS1662";

    // `Nuke.Components.IPublish`: the compiler stops at the first name.
    private static Claim InFull(IReadOnlyCollection<string> names) => at => at.Node.AncestorsAndSelf().Any(n => Dotted(n) is ["Nuke", ..] written && written.Any(names.Contains));

    // "`Nuke.Common.Logger.Info` is NUKE's, named in full": the name in the marker.
    private static bool InFullAsQuoted(ErrorSite at) =>
        at.Marker.Split('`') is [_, var quoted, ..] && at.Node.AncestorsAndSelf().Any(n => Dotted(n) is { Count: > 1 } && string.Concat(n.ToString().Where(c => !char.IsWhiteSpace(c))) == quoted);

    // `.Executes(() => DN.DotNetTasks.DotNetBuild())` where `DN` was NUKE's: with no type for what the lambda gives, no overload
    // of the call is the better one, and that is all the compiler says of it.
    private static bool NoOverload(ErrorSite at) => at.Error.Id == "CS0121" && at.Marker.Split('`') is [_, var quoted, ..]
        && at.Node.FirstAncestorOrSelf<InvocationExpressionSyntax>() is { } call && call.ArgumentList.Arguments is [{ Expression: LambdaExpressionSyntax { Body: InvocationExpressionSyntax given } }]
        && string.Concat(given.Expression.ToString().Where(c => !char.IsWhiteSpace(c))) == quoted;

    // `repo.Tags`, `repo?.Tags`, `repo is { Tags: .. }`.
    private static Claim Member(IReadOnlyCollection<string> names, params string[] on) => at =>
        at.Name is { } name && names.Contains(name.Identifier.Text) && (AfterDot(name) || name.Parent is NameColonSyntax or ExpressionColonSyntax || name.Ancestors().TakeWhile(n => n is MemberAccessExpressionSyntax).LastOrDefault()?.Parent is ExpressionColonSyntax)
            && IsOn(at, on);

    // The member that the marker is above, by its own name: nothing to override, or to implement.
    private static Claim Declared(IReadOnlyCollection<string> names) => at => HasNoBase(at.Error.Id) && DeclaredName(at.Node) is { } name && names.Contains(name);

    private static bool DeclaredAny(ErrorSite at) => (HasNoBase(at.Error.Id) && DeclaredName(at.Node) is not null) || at.Node.FirstAncestorOrSelf<ExplicitInterfaceSpecifierSyntax>() is not null;

    // Nothing to override, or another thing than what is there; no such member of the interface, or not an interface of the class.
    private static bool HasNoBase(string id) => id is "CS0115" or "CS0506" or "CS0507" or "CS0508" or "CS1715" or "CS0538" or "CS0539" or "CS0540" or "CS0550" or "CS0551";

    // The name; the properties NUKE's had; and when the attribute goes (`goes`: NUKE's names), those in it and in the type of its field.
    private static Claim Attribute(IReadOnlyCollection<string> names, IReadOnlyCollection<string> properties, IReadOnlySet<string>? goes) => at =>
    {
        if (at.Node.FirstAncestorOrSelf<AttributeSyntax>() is { } attribute)
        {
            if (!names.Contains(Syntax.AttributeName(attribute))) return false;
            if (at.Node == attribute || attribute.Name.Span.Contains(at.Node.Span)) return true;
            // `InvokedTargets = [nameof(Pack)]`: without the property, there is no type for the collection.
            if (at.Error.Id == "CS9176") return goes is not null && at.Node.Parent is AttributeArgumentSyntax;
            if (at.Name is not { } name) return false;
            if (name.Parent is NameEqualsSyntax or NameColonSyntax && name.FirstAncestorOrSelf<AttributeArgumentSyntax>()?.Parent?.Parent == attribute) return goes is not null || properties.Contains(name.Identifier.Text);
            if (goes is null || !IsBare(name, at)) return false;
            // `TeamCityAgentPlatform.Windows`: an enumeration for the attribute, which an older NUKE had.
            return goes.Contains(name.Identifier.Text)
                || (name.Parent is MemberAccessExpressionSyntax && name.Identifier.Text.Length > Syntax.AttributeName(attribute).Length && name.Identifier.Text.StartsWith(Syntax.AttributeName(attribute), StringComparison.Ordinal));
        }
        return goes is not null && at.Name is { } type && (goes.Contains(type.Identifier.Text) || names.Contains(type.Identifier.Text)) && InTypeOfMember(at.Node, names);
    };

    // A name in the arguments of the rule's call.
    private static Claim Within(IReadOnlyCollection<string> calls, IReadOnlyCollection<string> names) => at =>
        at.Name is { } name && names.Contains(name.Identifier.Text) && IsBare(name, at) && Calls(name).Any(c => CalledName(c) is { } called && calls.Contains(called.Identifier.Text));

    // An argument itself that is one of NUKE's static methods by name: `DeleteDirectory`, `AbsolutePathExtensions.DeleteDirectory`.
    private static Claim MethodGroup(IReadOnlyCollection<string> calls, IReadOnlySet<string> methods) => at =>
    {
        var whole = at.Node.Parent is MemberAccessExpressionSyntax access && access.Expression == at.Node ? access : at.Node;
        return DirectArgument(whole, calls) is { Expression: var given } && given == whole && Dotted(whole) is [.. var of, var method] && methods.Contains(method) && of is [] or ["AbsolutePathExtensions" or "FileSystemTasks"];
    };

    private static Claim TypeArgument(string generic, IReadOnlySet<string> names) => at =>
        at.Name is { } name && names.Contains(name.Identifier.Text) && name.Parent is TypeArgumentListSyntax { Parent: GenericNameSyntax of } && of.Identifier.Text == generic;

    private static Claim TypeOfMemberWith(string attribute) => at => at.Error.Id == "CS0246" && InTypeOfMember(at.Node, [attribute]);

    // `Configure<DotNetPackSettings> PackSettings`: a component's settings hook.
    private static bool TypeOfHook(ErrorSite at) => at.Name is { Identifier.Text: "Configure" } name && at.Node.FirstAncestorOrSelf<MemberDeclarationSyntax>() is PropertyDeclarationSyntax { Type: var type } && type.Span.Contains(name.Span);

    // A member that the marker names, missing from a component's interface or, by its bare name, from one that extends it.
    private static bool MemberSaid(ErrorSite at) => at.Error.Id is "CS1061" or "CS0117" or "CS0103" && at.Name is { } name && at.Quoted.Contains(name.Identifier.Text) && at.Says(name.Identifier.Text)
        && (at.Error.Id != "CS0103" || name.FirstAncestorOrSelf<TypeDeclarationSyntax>() is InterfaceDeclarationSyntax);

    // The one argument, or the type argument, of a target edge: "DependsOn(((IPack)this).Push) names ..".
    private static Claim QuotedTarget(IReadOnlyCollection<string> edges) => at =>
    {
        foreach (var node in at.Node.AncestorsAndSelf())
        {
            if (node is StatementSyntax or MemberDeclarationSyntax or AnonymousFunctionExpressionSyntax) return false;
            var edge = node.Parent switch
            {
                TypeArgumentListSyntax { Parent: GenericNameSyntax generic } when IsCall(generic) => generic,
                ArgumentListSyntax { Parent: InvocationExpressionSyntax call } => CalledName(call),
                _ => null,
            };
            if (edge is null || edge.Identifier.Text == "nameof") continue;
            return edges.Contains(edge.Identifier.Text) && Regex.IsMatch(at.Marker, $@"^: (NUKE's )?{edge.Identifier.Text}\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2))
                && at.Says(at.Name?.Identifier.Text ?? at.Node.ToString());
        }
        return false;
    };

    // ------------------------------------------------------------------ what Tamp's method takes in another form

    // An argument itself of one of the calls, or what a lambda there gives, that isn't what Tamp's method takes. Not what is inside it.
    private static Claim Argument(IReadOnlyCollection<string> calls, Func<string?, string?, bool> isIts, bool fromLambda = false) => at =>
    {
        if (DirectArgument(at.Node, calls) is null) return false;
        if (at.Error.Id == "CS1662") return isIts(null, null); // beside a CS0029, for the same value; it names no type
        if (Conversion(at) is not var (from, to)) return false;
        return (!fromLambda || from is null) && isIts(from, to);
    };

    // `() => A, () => B`: the second is where Tamp's has the text of the condition.
    private static Claim FurtherCondition(IReadOnlyCollection<string> calls) => at =>
        DirectArgument(at.Node, calls) is { Parent: ArgumentListSyntax list } argument && list.Arguments.IndexOf(argument) > 0 && Conversion(at) is var (_, to) && to == "string";

    private static Claim Parameter(IReadOnlyCollection<string> calls, IReadOnlyCollection<string> names) => at =>
        at.Error.Id == "CS1739" && at.Name is { Parent: NameColonSyntax { Parent: ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } } } name
            && names.Contains(name.Identifier.Text) && CalledName(call) is { } called && calls.Contains(called.Identifier.Text);

    // ------------------------------------------------------------------ values of another type now

    // A value of Tamp's type where NUKE's had more members, and was text by itself: a path, an argument, an operand.
    private static Claim ValueOf(string type) => at =>
    {
        if (Lacks(at, [type]) is not null) return true;
        if (at.Error.Id == "CS0019") return at.Quoted is [_, var left, var right] && ((Simple(left) == type && (IsText(right) || Simple(right) == type)) || (Simple(right) == type && IsText(left)));
        var (from, to) = at is { Error.Id: "CS0030", Quoted: [var cast, var wanted] } ? (cast, wanted) : Conversion(at) ?? (null, "");
        return from is not null && Regex.IsMatch(from, $@"(?<!\w){type}(?!\w)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2)) && IsText(to);
    };

    private static Claim OfType(string type) => at => at.Error.Id is "CS1061" or "CS1929" or "CS1503" or "CS0029" or "CS0030" or "CS1579" or "CS0021" && at.Quoted is [var of, ..] && Simple(of) == type;

    // The member that a type doesn't have, for one of these types.
    private static string? Lacks(ErrorSite at, IReadOnlyCollection<string>? types) =>
        at.Error.Id is "CS1061" or "CS0117" or "CS1929" && at.Quoted is [var type, var member, ..] && (types is null || types.Contains(Simple(type))) ? member : null;

    // What can't be converted to what; from a lambda, no type.
    private static (string? From, string To)? Conversion(ErrorSite at) => at.Error.Id switch
    {
        "CS0029" or "CS0266" or "CS1503" when at.Quoted is [var from, var to] => (from, to),
        "CS1660" when at.Quoted is [.., var to] => (null, to),
        _ => null,
    };

    private static bool IsText(string? type) => type is not null && Regex.IsMatch(type, @"(?<!\w)(string|AbsolutePath)(?!\w)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    // `Tamp.SolutionProject?` -> SolutionProject
    private static string Simple(string type) => type.Split('<')[0].Split('.')[^1].TrimEnd('?');

    // ------------------------------------------------------------------ the code around an error

    private static bool IsOn(ErrorSite at, string[] types) => types.Length == 0 || at.Quoted.Count == 0 || at.Error.Id is "CS0103" or "CS1501" // "No overload for method 'OnlyWhen' takes 3 arguments": of what, it doesn't say
        || (at.Error.Id is "CS1061" or "CS0117" or "CS1929" ? types.Contains(Simple(at.Quoted[0])) : types.Any(t => at.Error.Message.Contains(t, StringComparison.Ordinal)));

    private static bool AfterDot(SimpleNameSyntax name) => name.Parent is MemberBindingExpressionSyntax || (name.Parent is MemberAccessExpressionSyntax access && access.Name == name);

    // Not a member of something else, nor a label: `X`, `X.Y`, `this.X`, `Build.X`.
    private static bool IsBare(SimpleNameSyntax name, ErrorSite at) => name.Parent switch
    {
        MemberAccessExpressionSyntax access when access.Name == name => access.Expression is ThisExpressionSyntax or BaseExpressionSyntax
            || (Dotted(access.Expression) is [.., var of] && (of is "NukeBuild" or "INukeBuild" or nameof(TampBuild) || at.BuildClasses.Contains(of)))
            || at.Marker.Contains($" {access} was left as written", StringComparison.Ordinal),
        QualifiedNameSyntax qualified => qualified.Left == name,
        MemberBindingExpressionSyntax or NameColonSyntax or NameEqualsSyntax => false,
        _ => true,
    };

    private static bool IsCall(SimpleNameSyntax name) => name.Parent switch
    {
        InvocationExpressionSyntax call => call.Expression == name,
        MemberAccessExpressionSyntax access => access.Name == name && access.Parent is InvocationExpressionSyntax call && call.Expression == access,
        MemberBindingExpressionSyntax binding => binding.Parent is InvocationExpressionSyntax,
        _ => false,
    };

    private static SimpleNameSyntax? CalledName(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name,
        MemberBindingExpressionSyntax binding => binding.Name,
        SimpleNameSyntax name => name,
        _ => null,
    };

    // The calls that a node is in the arguments of, in its statement or member.
    private static IEnumerable<InvocationExpressionSyntax> Calls(SyntaxNode node) => node.Ancestors().TakeWhile(n => n is not (StatementSyntax or MemberDeclarationSyntax))
        .OfType<InvocationExpressionSyntax>().Where(c => c.ArgumentList.Span.Contains(node.Span));

    // The argument, of one of these calls, that the node is the value of: `x`, `(x)`, `c ? x : y`, `() => x`, or the lambda.
    private static ArgumentSyntax? DirectArgument(SyntaxNode node, IReadOnlyCollection<string> calls) =>
        DirectArgument(node) is { Parent.Parent: InvocationExpressionSyntax call } argument && CalledName(call) is { } called && calls.Contains(called.Identifier.Text) ? argument : null;

    private static ArgumentSyntax? DirectArgument(SyntaxNode node)
    {
        var value = node;
        while (value.Parent is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression }
            || (value.Parent is ConditionalExpressionSyntax choice && choice.Condition != value)) value = value.Parent!;
        if (value.Parent is LambdaExpressionSyntax lambda && lambda.Body == value) value = lambda;
        return value is ExpressionSyntax && value.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax } argument ? argument : null;
    }

    private static SyntaxNode Inner(SyntaxNode node) => node is ParenthesizedExpressionSyntax parenthesized ? Inner(parenthesized.Expression) : node;

    // `A.B.C` as [A, B, C]; null when it isn't only names.
    private static List<string>? Dotted(SyntaxNode node) => node switch
    {
        SimpleNameSyntax name => [name.Identifier.Text],
        AliasQualifiedNameSyntax alias => [alias.Name.Identifier.Text],
        QualifiedNameSyntax qualified => Dotted(qualified.Left) is { } left ? [.. left, qualified.Right.Identifier.Text] : null,
        MemberAccessExpressionSyntax access => Dotted(access.Expression) is { } left ? [.. left, access.Name.Identifier.Text] : null,
        _ => null,
    };

    private static string? DeclaredName(SyntaxNode node) => node switch
    {
        MethodDeclarationSyntax method => method.Identifier.Text,
        PropertyDeclarationSyntax property => property.Identifier.Text,
        VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax } field => field.Identifier.Text,
        _ => null,
    };

    // In the type of a field or property that has one of these attributes.
    private static bool InTypeOfMember(SyntaxNode node, IReadOnlyCollection<string> attributes)
    {
        var (type, lists) = node.FirstAncestorOrSelf<MemberDeclarationSyntax>() switch
        {
            BaseFieldDeclarationSyntax field => (field.Declaration.Type, field.AttributeLists),
            PropertyDeclarationSyntax property => (property.Type, property.AttributeLists),
            _ => ((TypeSyntax?)null, default),
        };
        return type?.Span.Contains(node.Span) == true && lists.SelectMany(l => l.Attributes).Any(a => attributes.Contains(Syntax.AttributeName(a)));
    }

    private static bool IsTypeParameter(SyntaxNode node, string name) => node.Ancestors().Any(n => n switch
    {
        MethodDeclarationSyntax method => method.TypeParameterList,
        LocalFunctionStatementSyntax function => function.TypeParameterList,
        TypeDeclarationSyntax type => type.TypeParameterList,
        _ => null,
    } is { } list && list.Parameters.Any(p => p.Identifier.Text == name));

    // ------------------------------------------------------------------ out of the mapping

    private static IReadOnlyCollection<string>? Called(MappingRule rule) => Verifier.Renamed(rule) is { } to ? [.. rule.Names, to] : rule.Names;

    // NUKE's names that an attribute which goes can have in it, and that have no marker of their own there: those of its enumerations,
    // and what an identifier's rule is about (`InvokedTargets = new[] { nameof(IPublish.Publish) }`).
    private static HashSet<string> OfNuke(MigrationMapping mapping) => mapping.NukeNames.Values
        .SelectMany(n => (string?[])[n.CiHost, .. n.Types, .. n.Attributes, .. n.Classes.Keys]).OfType<string>().Select(n => n.Split('`')[0])
        .Concat(mapping.Rules.Where(r => r.MatchKind == "identifier").SelectMany(r => r.Names)).ToHashSet(StringComparer.Ordinal);

    private static HashSet<string> Hosts(MigrationMapping mapping) => mapping.NukeNames.Values.Select(n => n.CiHost).OfType<string>().ToHashSet(StringComparer.Ordinal);

    private static HashSet<string> SettingsOf(IEnumerable<ToolFamily> families) => families.SelectMany(f => f.Verbs.Keys).Select(v => v + "Settings").ToHashSet(StringComparer.Ordinal);
}
