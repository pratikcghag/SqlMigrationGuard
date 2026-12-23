using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Text;

namespace SqlMigrationGuard.Analyzers;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(SqlGuardSuppressionCodeFixProvider)), Shared]
public sealed class SqlGuardSuppressionCodeFixProvider : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(
        "SMG001", "SMG002", "SMG003", "SMG004", "SMG005", "SMG006", "SMG007", "SMG008",
        "SMG010", "SMG012", "SMG015", "SMG017", "SMG018", "SMG019", "SMG020",
        "SMG021", "SMG022", "SMG024", "SMG025", "SMG026", "SMG027", "SMG029");

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        foreach (var diagnostic in context.Diagnostics)
        {
            var ruleId = diagnostic.Id;
            context.RegisterCodeFix(
                CodeAction.Create(
                    title: $"Suppress {ruleId} with // sqlguard-ignore (reviewed zero-downtime exception)",
                    createChangedDocument: ct => InsertSuppressionCommentAsync(context.Document, diagnostic.Location.SourceSpan, ruleId, ct),
                    equivalenceKey: $"SqlGuardIgnore_{ruleId}"),
                diagnostic);
        }

        return Task.CompletedTask;
    }

    private static async Task<Document> InsertSuppressionCommentAsync(
        Document document,
        TextSpan span,
        string ruleId,
        CancellationToken ct)
    {
        var text = await document.GetTextAsync(ct).ConfigureAwait(false);
        var line = text.Lines.GetLineFromPosition(span.Start);
        var lineText = line.ToString();

        var indentLen = 0;
        while (indentLen < lineText.Length && char.IsWhiteSpace(lineText[indentLen]))
            indentLen++;

        var indent = lineText.Substring(0, indentLen);
        var newline = text.ToString().Contains("\r\n") ? "\r\n" : "\n";
        var insertion = $"{indent}// sqlguard-ignore: {ruleId} -- reviewed for zero-downtime rollout{newline}";

        var updatedText = text.WithChanges(new TextChange(new TextSpan(line.Start, 0), insertion));
        return document.WithText(updatedText);
    }
}
