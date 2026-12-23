using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Tamp.Migrate.Rewriting;

namespace Tamp.Migrate.Verify;

/// <summary>
/// Ties each compiler error of a migrated build to the <c>TAMP-MIGRATE</c> marker that accounts for it, or
/// to none. Pure: it reads the sources as they stand (the markers are the ones in the files now, so it works
/// the same after a person or an agent has resolved some) and compiles nothing.
///
/// An error is flagged in one of three ways, tried in this order. Everything else is unflagged.
/// <list type="number">
/// <item><b>In place.</b> It starts inside the using, statement or member a marker sits on (the innermost
/// one). A marker above a <em>type</em> is the exception: it does not claim the type's body, or even its whole
/// header. It claims only the header entries its rule names (the attribute, the base-list entry), because a
/// marker for one interface says nothing about the others in the list.</item>
/// <item><b>At a declaration.</b> The expression that fails names a field, property, method or event of the
/// build whose declaration carries a marker: <c>GitRepository.Tags</c> under the marker on the
/// <c>[GitRepository]</c> field.</item>
/// <item><b>At the build project.</b> It is on a <c>using</c> for a namespace that isn't NUKE's and no longer
/// resolves, and the build project carries its marker: a package NUKE brought in transitively.</item>
/// </list>
/// What it deliberately doesn't do: guess where a name that can't be found came from. A missing
/// <c>ForEach</c> could belong to a kept, marked <c>using Nuke.Common.Utilities.Collections</c> or to a
/// namespace the rewriter mapped and dropped; nothing in the source says which, so it stays unflagged.
/// </summary>
internal sealed class ErrorAttributor
{
    private static readonly Regex Marker = new(
        NukeMigrator.MarkerPrefix + @"\((?<id>[^)\s]+)\)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest);

    private readonly Dictionary<string, FileModel> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FlaggedBy> _declarations = new(StringComparer.Ordinal);
    private readonly FlaggedBy? _project;

    /// <param name="sources">The build's C# files as they are now; paths relative to the repository root.</param>
    /// <param name="project">The build project, for the marker in it; null when there is none.</param>
    /// <param name="ruleNames">
    /// The names a rule matches (<c>mapping.yaml</c>'s <c>match.names</c>), by rule id: what a marker above a
    /// type declaration is about. Empty for an id the mapping doesn't have.
    /// </param>
    public ErrorAttributor(IEnumerable<SourceFile> sources, SourceFile? project, Func<string, IReadOnlyCollection<string>> ruleNames)
    {
        foreach (var source in sources)
        {
            var model = FileModel.Create(source, ruleNames);
            _files[source.Path] = model;
            foreach (var (name, by) in model.Declarations) _declarations.TryAdd(name, by);
        }
        _project = project is null ? null : ProjectMarker(project);
    }

    public IReadOnlyList<VerifiedError> Attribute(IEnumerable<CompilerError> errors) =>
        errors.Select(e => new VerifiedError(e.File, e.Line, e.Column, e.EndLine, e.EndColumn, e.Id, e.Message, FlaggedBy(e))).ToList();

    /// <param name="e">An error whose <see cref="CompilerError.File"/> is relative to the repository root.</param>
    private FlaggedBy? FlaggedBy(CompilerError e)
    {
        if (e.File is null || !_files.TryGetValue(e.File, out var file) || file.Span(e) is not { } span) return null;

        // 1. In place: the innermost marked span the error starts in.
        var region = file.Regions.Where(r => r.Span.Contains(span.Start)).OrderBy(r => r.Span.Length).ThenBy(r => r.Line).FirstOrDefault();
        if (region is not null) return new FlaggedBy(FlaggedVia.Marker, region.RuleId, e.File, region.Line);

        var node = file.Root.FindNode(span, getInnermostNodeForTie: true);

        // 3. At the build project. (Tried before 2 only because a using directive has no expression to look at.)
        if (node.FirstAncestorOrSelf<UsingDirectiveSyntax>() is { } directive)
            return _project is not null && e.Id is "CS0246" or "CS0234" && !IsNuke(directive) ? _project : null;

        // 2. At a declaration: the failing expression names a flagged member of the build.
        if (Scope(node) is { } scope)
            foreach (var name in References(scope))
                if (_declarations.TryGetValue(name, out var declaration)) return declaration;

        return null;
    }

    /// <summary>
    /// The expression an error is about. For "X has no member Y" the compiler underlines <c>Y</c>, and what
    /// matters is <c>X</c>: the receiver. Otherwise it is the expression the compiler underlined. Null when
    /// the error isn't on an expression (a member's signature, say): there is nothing it "names".
    /// </summary>
    private static ExpressionSyntax? Scope(SyntaxNode node) => node switch
    {
        { Parent: MemberAccessExpressionSyntax access } when access.Name == node => access.Expression,
        { Parent: MemberBindingExpressionSyntax binding } when binding.Name == node
            && binding.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>() is { } conditional => conditional.Expression,
        ArgumentSyntax argument => argument.Expression,
        ExpressionSyntax expression => expression,
        _ => null,
    };

    /// <summary>
    /// The names an expression reads as its own (<c>X</c>, <c>this.X</c>), not as someone else's member
    /// (<c>y.X</c>). Lambda bodies are not searched: an error on a whole lambda isn't about every name in it.
    /// </summary>
    private static IEnumerable<string> References(ExpressionSyntax scope) =>
        scope.DescendantNodesAndSelf(n => n is not AnonymousFunctionExpressionSyntax)
            .OfType<IdentifierNameSyntax>()
            .Where(id => id.Parent switch
            {
                MemberAccessExpressionSyntax access when access.Name == id => access.Expression is ThisExpressionSyntax or BaseExpressionSyntax,
                MemberBindingExpressionSyntax or QualifiedNameSyntax or NameColonSyntax or NameEqualsSyntax => false,
                AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } assignment when assignment.Left == id => false,
                _ => true,
            })
            .Select(id => id.Identifier.Text);

    private static bool IsNuke(UsingDirectiveSyntax directive) =>
        directive.Name?.ToString() is { } name && (name == "Nuke" || name.StartsWith("Nuke.", StringComparison.Ordinal));

    // `<!-- TAMP-MIGRATE(boilerplate.build-project): ... -->` in the build project.
    private static FlaggedBy? ProjectMarker(SourceFile project)
    {
        var match = Marker.Match(project.Text);
        if (!match.Success) return null;
        var line = project.Text.AsSpan(0, match.Index).Count('\n') + 1;
        return new FlaggedBy(FlaggedVia.BuildProject, match.Groups["id"].Value, project.Path, line);
    }

    private sealed record Region(TextSpan Span, string RuleId, int Line);

    private sealed class FileModel
    {
        public required SyntaxNode Root { get; init; }
        public required SourceText Text { get; init; }
        public List<Region> Regions { get; } = [];
        public List<(string Name, FlaggedBy By)> Declarations { get; } = [];

        public static FileModel Create(SourceFile source, Func<string, IReadOnlyCollection<string>> ruleNames)
        {
            var tree = CSharpSyntaxTree.ParseText(source.Text, ParseOptions, source.Path);
            var model = new FileModel { Root = tree.GetRoot(), Text = tree.GetText() };

            foreach (var trivia in model.Root.DescendantTrivia())
            {
                if (!trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) && !trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)) continue;
                var matches = Marker.Matches(trivia.ToString());
                if (matches.Count == 0) continue;

                // A comment before a token belongs to what that token starts; after one (end of line), to what it ends.
                var token = trivia.Token;
                var leading = trivia.SpanStart < token.SpanStart;
                // Above a `}` or the end of the file: the code it was written for is gone.
                if (leading && (token.IsKind(SyntaxKind.CloseBraceToken) || token.IsKind(SyntaxKind.EndOfFileToken))) continue;
                var anchor = token.Parent?.AncestorsAndSelf().FirstOrDefault(n =>
                    n is (StatementSyntax and not BlockSyntax) or MemberDeclarationSyntax or UsingDirectiveSyntax);
                if (anchor is null) continue;

                var line = model.Text.Lines.GetLineFromPosition(trivia.SpanStart).LineNumber + 1;
                foreach (var id in matches.Select(m => m.Groups["id"].Value))
                {
                    foreach (var span in Claimed(anchor, ruleNames(id)))
                        model.Regions.Add(new Region(span, id, line));
                    foreach (var name in Declared(anchor))
                        model.Declarations.Add((name, new FlaggedBy(FlaggedVia.Declaration, id, source.Path, line)));
                }
            }
            return model;
        }

        /// <summary>The 0-based span of an error in this file; null when its position isn't in the text (the file changed).</summary>
        public TextSpan? Span(CompilerError e)
        {
            if (Position(e.Line, e.Column) is not { } start) return null;
            var end = Position(e.EndLine, e.EndColumn) ?? start;
            return TextSpan.FromBounds(start, Math.Max(start, end));
        }

        private int? Position(int line, int column)
        {
            if (line < 1 || line > Text.Lines.Count || column < 1) return null;
            var textLine = Text.Lines[line - 1];
            var position = textLine.Start + column - 1;
            return position <= textLine.EndIncludingLineBreak ? position : null;
        }

        // What a marker on this node claims by containment.
        private static IEnumerable<TextSpan> Claimed(SyntaxNode anchor, IReadOnlyCollection<string> names) => anchor switch
        {
            BaseTypeDeclarationSyntax type => type.AttributeLists.SelectMany(l => l.Attributes)
                .Where(a => names.Contains(Syntax.AttributeName(a))).Select(a => a.Span)
                .Concat((type.BaseList?.Types ?? default).Where(t => SimpleName(t.Type) is { } n && names.Contains(n)).Select(t => t.Span)),
            BaseNamespaceDeclarationSyntax => [],
            _ => [anchor.Span],
        };

        // The members a marker flags at their declaration. Types aren't among them: a marker above a class is
        // about an entry in its header, and every error in the build that mentions the class would otherwise ride on it.
        private static IEnumerable<string> Declared(SyntaxNode anchor) => anchor switch
        {
            BaseFieldDeclarationSyntax field => field.Declaration.Variables.Select(v => v.Identifier.Text),
            PropertyDeclarationSyntax property => [property.Identifier.Text],
            MethodDeclarationSyntax method => [method.Identifier.Text],
            EventDeclarationSyntax @event => [@event.Identifier.Text],
            _ => [],
        };

        private static string? SimpleName(TypeSyntax type) => type switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.Text,
            AliasQualifiedNameSyntax a => a.Name.Identifier.Text,
            SimpleNameSyntax s => s.Identifier.Text,
            _ => null,
        };
    }
}
