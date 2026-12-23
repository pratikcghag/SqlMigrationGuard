using SqlMigrationGuard.Core.Configuration;
using SqlMigrationGuard.Core.Models;
using SqlMigrationGuard.Core.Parsing;
using SqlMigrationGuard.Core.Rules;

namespace SqlMigrationGuard.Core.Analyzers;

public sealed class MigrationAnalyzer
{
    private readonly IReadOnlyList<IMigrationRule> _rules;

    public MigrationAnalyzer(IReadOnlyList<IMigrationRule>? rules = null)
    {
        _rules = rules ?? RuleCatalog.All;
    }

    public AnalysisReport AnalyzePath(string path, SqlGuardConfig? config = null, bool applyBaseline = true)
    {
        config ??= SqlGuardConfig.DiscoverOrDefault(path);

        AnalysisReport report;
        if (File.Exists(path))
        {
            report = AnalyzeFiles([path], config);
        }
        else if (Directory.Exists(path))
        {
            var candidateFiles = Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories)
                .Where(f => !ShouldSkipPath(f))
                .Where(f =>
                {
                    var ext = Path.GetExtension(f);
                    return ext.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".sql", StringComparison.OrdinalIgnoreCase);
                });

            report = AnalyzeFiles(candidateFiles, config);
        }
        else
        {
            throw new DirectoryNotFoundException($"Path not found: {path}");
        }

        return ApplyConfiguredBaseline(report, config, applyBaseline);
    }

    public AnalysisReport AnalyzeGitDiff(string repoPath, string diffBase, SqlGuardConfig? config = null, bool applyBaseline = true)
    {
        config ??= SqlGuardConfig.DiscoverOrDefault(repoPath);
        var changedFiles = GitDiffResolver.GetChangedMigrationFiles(repoPath, diffBase);
        var report = AnalyzeFiles(changedFiles, config);
        return ApplyConfiguredBaseline(report, config, applyBaseline);
    }

    public AnalysisReport AnalyzeFiles(IEnumerable<string> filePaths, SqlGuardConfig? config = null)
    {
        config ??= SqlGuardConfig.Default;
        var scannedFiles = new List<string>();
        var allFindings = new List<MigrationFinding>();

        // One history per folder. Projects often keep the same migrations once per database provider or
        // DbContext, each in its own folder, and those describe separate databases.
        var timelines = new Dictionary<string, SchemaTimeline>(StringComparer.OrdinalIgnoreCase);

        // Sort chronologically by filename so cross-migration schema timeline tracks tables & indexes in order.
        var orderedFiles = filePaths
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f, StringComparer.OrdinalIgnoreCase);

        foreach (var file in orderedFiles)
        {
            if (ShouldSkipPath(file) || config.IsPathExcluded(file) || !File.Exists(file))
                continue;

            var content = File.ReadAllText(file);
            var kind = DetectKind(file, content);
            if (kind is null)
                continue;

            scannedFiles.Add(file);
            var parsed = RuleCatalog.ParseForKind(content, kind.Value);
            var folder = Path.GetDirectoryName(Path.GetFullPath(file)) ?? string.Empty;
            if (!timelines.TryGetValue(folder, out var timeline))
                timelines[folder] = timeline = new SchemaTimeline();
            parsed.PriorTimeline = timeline;
            allFindings.AddRange(EvaluateParsed(file, content, kind.Value, parsed, config));
            timeline.RecordMigration(file, parsed);
        }

        var ordered = allFindings
            .OrderByDescending(f => f.Severity)
            .ThenBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.LineNumber)
            .ToList();

        return new AnalysisReport(scannedFiles, ordered);
    }

    public IReadOnlyList<MigrationFinding> AnalyzeContent(
        string fileName,
        string content,
        MigrationFileKind kind,
        SqlGuardConfig? config = null)
    {
        config ??= SqlGuardConfig.Default;
        var parsed = RuleCatalog.ParseForKind(content, kind);
        return EvaluateParsed(fileName, content, kind, parsed, config);
    }

    private static AnalysisReport ApplyConfiguredBaseline(AnalysisReport report, SqlGuardConfig config, bool applyBaseline)
    {
        if (!applyBaseline || string.IsNullOrWhiteSpace(config.BaselinePath) || !File.Exists(config.BaselinePath))
            return report;

        var store = BaselineStore.LoadFromFile(config.BaselinePath);
        return store.FilterReport(report);
    }

    private IReadOnlyList<MigrationFinding> EvaluateParsed(
        string fileName,
        string content,
        MigrationFileKind kind,
        ParsedMigration parsed,
        SqlGuardConfig config)
    {
        var findings = new List<MigrationFinding>();

        foreach (var rule in _rules)
        {
            if (config.IsRuleDisabled(rule.Metadata.Id))
                continue;

            if (config.Dialect != DatabaseDialect.All
                && rule.SupportedDialect != DatabaseDialect.All
                && rule.SupportedDialect != config.Dialect)
            {
                continue;
            }

            var effectiveSeverity = config.ResolveSeverity(rule.Metadata.Id, rule.Metadata.DefaultSeverity);
            foreach (var rawFinding in rule.Evaluate(fileName, content, kind, parsed))
            {
                var adjusted = ApplyEngineAndTablePolicies(rawFinding, effectiveSeverity, config);
                if (adjusted is not null)
                    findings.Add(adjusted);
            }
        }

        return findings
            .OrderByDescending(f => f.Severity)
            .ThenBy(f => f.LineNumber)
            .ToList();
    }

    private static MigrationFinding? ApplyEngineAndTablePolicies(
        MigrationFinding finding,
        Severity configuredSeverity,
        SqlGuardConfig config)
    {
        var current = finding.Severity == configuredSeverity
            ? finding
            : finding with { Severity = configuredSeverity };

        // Engine-edition smarts: SQL Server Standard / Express does not support WITH (ONLINE = ON)
        if (current.RuleId == "SMG005" && config.IsSqlServerStandardEdition)
        {
            current = current with
            {
                Message = "CREATE INDEX acquires table locks during build (SQL Server Standard Edition does not support ONLINE = ON).",
                Remediation = "SQL Server Standard Edition rejects WITH (ONLINE = ON); run during a low-traffic maintenance window with SET LOCK_TIMEOUT 5000."
            };
        }
        else if (current.RuleId == "SMG027" && config.IsSqlServerStandardEdition)
        {
            current = current with
            {
                Message = "ALTER INDEX REBUILD acquires table locks during rebuild (SQL Server Standard Edition does not support ONLINE = ON).",
                Remediation = "SQL Server Standard Edition rejects WITH (ONLINE = ON); use ALTER INDEX ... REORGANIZE (always online) or schedule during a maintenance window."
            };
        }

        // Protected-table governance: escalate Warning/Info hazards on high-traffic core tables to Error
        if (current.Severity < Severity.Error && config.IsProtectedTable(current.TargetTable))
        {
            current = current with
            {
                Severity = Severity.Error,
                Message = $"{current.Message} [Protected table policy '{ParsedMigration.NormalizeIdentifier(current.TargetTable)}': escalated to Error]"
            };
        }

        return current;
    }

    public static MigrationFileKind? DetectKind(string filePath, string content)
    {
        var ext = Path.GetExtension(filePath);
        if (ext.Equals(".sql", StringComparison.OrdinalIgnoreCase))
            return MigrationFileKind.TSqlScript;

        if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            if (filePath.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
                || filePath.EndsWith("ModelSnapshot.cs", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (content.Contains("MigrationBuilder", StringComparison.Ordinal))
                return MigrationFileKind.EfCoreMigration;
        }

        return null;
    }

    private static bool ShouldSkipPath(string filePath)
    {
        var normalized = filePath.Replace('\\', '/');
        return normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/.git/", StringComparison.OrdinalIgnoreCase);
    }
}
