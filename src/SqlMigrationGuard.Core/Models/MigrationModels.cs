namespace SqlMigrationGuard.Core.Models;

public enum Severity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

public enum MigrationFileKind
{
    EfCoreMigration = 0,
    TSqlScript = 1
}

public sealed record RuleMetadata(
    string Id,
    Severity DefaultSeverity,
    string Title,
    string Description,
    string Remediation,
    string LockImpact = "");

public sealed record MigrationFinding(
    string RuleId,
    Severity Severity,
    string FilePath,
    int LineNumber,
    string Title,
    string Message,
    string Remediation,
    string CodeSnippet,
    string? TargetTable = null,
    string LockImpact = "",
    string? MigrationId = null);

public sealed record AnalysisReport(
    IReadOnlyList<string> ScannedFiles,
    IReadOnlyList<MigrationFinding> Findings,
    int SuppressedByBaselineCount = 0)
{
    public int ErrorCount => Findings.Count(f => f.Severity == Severity.Error);
    public int WarningCount => Findings.Count(f => f.Severity == Severity.Warning);
    public int InfoCount => Findings.Count(f => f.Severity == Severity.Info);

    public bool ShouldFail(Severity failOnThreshold) =>
        Findings.Any(f => f.Severity >= failOnThreshold);
}
