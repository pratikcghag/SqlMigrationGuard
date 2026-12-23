using System.Net;
using System.Text;
using System.Text.Json;
using SqlMigrationGuard.Core.Models;
using SqlMigrationGuard.Core.Planning;
using SqlMigrationGuard.Core.Rules;

namespace SqlMigrationGuard.Cli.Formatters;

public static class ReportFormatter
{
    public const string StickyCommentMarker = "<!-- sqlmigrationguard-sticky-comment -->";

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string Format(AnalysisReport report, string format) =>
        format.ToLowerInvariant() switch
        {
            "json" => FormatJson(report),
            "markdown" or "md" => FormatMarkdown(report),
            "pr-comment" or "sticky" => FormatStickyPrComment(report),
            "sarif" => FormatSarif(report),
            "html" => FormatHtml(report),
            "azdo" or "azure-devops" or "vso" => FormatAzureDevOps(report),
            _ => FormatText(report)
        };

    public static string FormatText(AnalysisReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"SqlMigrationGuard: Scanned {report.ScannedFiles.Count} migration file(s)");
        var baselineNote = report.SuppressedByBaselineCount > 0
            ? $" ({report.SuppressedByBaselineCount} historical finding(s) suppressed by baseline)"
            : string.Empty;
        sb.AppendLine($"Summary: {report.ErrorCount} error(s), {report.WarningCount} warning(s), {report.InfoCount} info{baselineNote}");
        sb.AppendLine();

        if (report.Findings.Count == 0)
        {
            sb.AppendLine("PASS: No SQL Server / PostgreSQL / EF Core migration hazards detected.");
            return sb.ToString();
        }

        foreach (var f in report.Findings)
        {
            var tag = f.Severity.ToString().ToUpperInvariant();
            sb.AppendLine($"[{tag}] {f.RuleId}: {f.Title}");
            var migSuffix = !string.IsNullOrWhiteSpace(f.MigrationId) ? $" (MigrationId: {f.MigrationId})" : string.Empty;
            sb.AppendLine($"  Location:    {f.FilePath}:{f.LineNumber}{migSuffix}");
            if (!string.IsNullOrWhiteSpace(f.LockImpact))
                sb.AppendLine($"  Lock Impact: {f.LockImpact}");
            if (!string.IsNullOrWhiteSpace(f.CodeSnippet))
                sb.AppendLine($"  Snippet:     {f.CodeSnippet}");
            sb.AppendLine($"  Detail:      {f.Message}");
            sb.AppendLine($"  Remediation: {f.Remediation}");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static string FormatAzureDevOps(AnalysisReport report)
    {
        var sb = new StringBuilder();
        var baselineNote = report.SuppressedByBaselineCount > 0
            ? $" ({report.SuppressedByBaselineCount} baselined)"
            : string.Empty;
        sb.AppendLine($"##[section]SqlMigrationGuard v4.2.0 scanned {report.ScannedFiles.Count} migration file(s): {report.ErrorCount} error(s), {report.WarningCount} warning(s), {report.InfoCount} info{baselineNote}.");

        if (report.Findings.Count == 0)
        {
            sb.AppendLine("##[section]PASS: Zero SQL Server, PostgreSQL, or EF Core migration hazards detected.");
            return sb.ToString();
        }

        foreach (var f in report.Findings)
        {
            var cleanPath = SanitizeAzDoProperty(f.FilePath.Replace('\\', '/'));
            var migPart = !string.IsNullOrWhiteSpace(f.MigrationId) ? $" [MigrationId: {f.MigrationId}]" : string.Empty;
            var lockPart = !string.IsNullOrWhiteSpace(f.LockImpact) ? $" [Lock: {f.LockImpact}]" : string.Empty;
            var body = SanitizeAzDoMessage($"{f.RuleId}: {f.Message}{migPart}{lockPart} Remediation: {f.Remediation}");

            if (f.Severity == Severity.Info)
            {
                sb.AppendLine($"##[command][INFO] {cleanPath}:{f.LineNumber} {body}");
            }
            else
            {
                var issueType = f.Severity == Severity.Error ? "error" : "warning";
                sb.AppendLine($"##vso[task.logissue type={issueType};sourcepath={cleanPath};linenumber={f.LineNumber};code={f.RuleId};]{body}");
            }
        }

        return sb.ToString();
    }

    public static string FormatJson(AnalysisReport report) =>
        JsonSerializer.Serialize(new
        {
            scannedFiles = report.ScannedFiles,
            summary = new
            {
                errors = report.ErrorCount,
                warnings = report.WarningCount,
                info = report.InfoCount,
                suppressedByBaseline = report.SuppressedByBaselineCount,
                total = report.Findings.Count
            },
            findings = report.Findings.Select(f => new
            {
                ruleId = f.RuleId,
                severity = f.Severity.ToString().ToLowerInvariant(),
                filePath = f.FilePath,
                lineNumber = f.LineNumber,
                migrationId = f.MigrationId,
                targetTable = f.TargetTable,
                lockImpact = f.LockImpact,
                title = f.Title,
                message = f.Message,
                remediation = f.Remediation,
                codeSnippet = f.CodeSnippet
            })
        }, PrettyJson);

    public static string FormatMarkdown(AnalysisReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## SqlMigrationGuard Report");
        sb.AppendLine();
        var baselineNote = report.SuppressedByBaselineCount > 0
            ? $" _({report.SuppressedByBaselineCount} historical finding(s) suppressed by baseline)_"
            : string.Empty;
        sb.AppendLine($"Scanned **{report.ScannedFiles.Count}** file(s): **{report.ErrorCount} error(s)**, **{report.WarningCount} warning(s)**.{baselineNote}");
        sb.AppendLine();

        if (report.Findings.Count == 0)
        {
            sb.AppendLine("No migration safety hazards detected.");
            return sb.ToString();
        }

        sb.AppendLine("| Severity | Rule | Location | Lock Impact | Issue | Remediation |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- |");

        foreach (var f in report.Findings)
        {
            var file = Path.GetFileName(f.FilePath);
            var loc = string.IsNullOrWhiteSpace(f.MigrationId)
                ? $"`{file}:{f.LineNumber}`"
                : $"`{file}:{f.LineNumber}` (`{f.MigrationId}`)";
            var lockLabel = string.IsNullOrWhiteSpace(f.LockImpact) ? "-" : EscapePipe(f.LockImpact);
            sb.AppendLine($"| **{f.Severity}** | `{f.RuleId}` | {loc} | {lockLabel} | {EscapePipe(f.Message)} | {EscapePipe(f.Remediation)} |");
        }

        return sb.ToString();
    }

    public static string FormatStickyPrComment(AnalysisReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine(StickyCommentMarker);

        var statusBadge = report.ErrorCount > 0
            ? "❌ **Action Required**"
            : report.WarningCount > 0
                ? "⚠️ **Review Recommended**"
                : "✅ **Safe to Deploy**";

        sb.AppendLine($"## SqlMigrationGuard: {statusBadge}");
        sb.AppendLine();
        var baselineNote = report.SuppressedByBaselineCount > 0
            ? $" · **{report.SuppressedByBaselineCount}** baselined"
            : string.Empty;
        sb.AppendLine($"Scanned **{report.ScannedFiles.Count}** migration file(s): **{report.ErrorCount}** error(s), **{report.WarningCount}** warning(s), **{report.InfoCount}** info{baselineNote}.");
        sb.AppendLine();

        if (report.Findings.Count == 0)
        {
            sb.AppendLine("No destructive DDL, offline index locks, or zero-downtime hazards detected in this pull request.");
            return sb.ToString();
        }

        sb.AppendLine("| Severity | Rule | Location | Lock Impact | Issue | Remediation |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- |");

        foreach (var f in report.Findings)
        {
            var file = Path.GetFileName(f.FilePath);
            var ruleLink = $"[`{f.RuleId}`](https://pratikcghag.github.io/SqlMigrationGuard/#{f.RuleId})";
            var loc = string.IsNullOrWhiteSpace(f.MigrationId)
                ? $"`{file}:{f.LineNumber}`"
                : $"`{file}:{f.LineNumber}`<br/><sub>`{f.MigrationId}`</sub>";
            var lockLabel = string.IsNullOrWhiteSpace(f.LockImpact) ? "-" : $"`{EscapePipe(f.LockImpact)}`";
            sb.AppendLine($"| **{f.Severity}** | {ruleLink} | {loc} | {lockLabel} | {EscapePipe(f.Message)} | {EscapePipe(f.Remediation)} |");
        }

        var plans = ExpandContractPlanner.BuildPlans(report);
        if (plans.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("<details>");
            sb.AppendLine($"<summary><strong>Zero-Downtime Expand-Contract Remediation Plan ({plans.Count} item(s))</strong></summary>");
            sb.AppendLine();
            sb.Append(ExpandContractPlanner.FormatPlansMarkdown(plans));
            sb.AppendLine("</details>");
        }

        return sb.ToString();
    }

    public static string FormatSarif(AnalysisReport report)
    {
        var sarif = new
        {
            version = "2.1.0",
            schema = "https://json.schemastore.org/sarif-2.1.0.json",
            runs = new[]
            {
                new
                {
                    tool = new
                    {
                        driver = new
                        {
                            name = "SqlMigrationGuard",
                            version = "4.2.0",
                            informationUri = "https://pratikcghag.github.io/SqlMigrationGuard/",
                            rules = RuleCatalog.All.Select(r => new
                            {
                                id = r.Metadata.Id,
                                name = r.Metadata.Title,
                                shortDescription = new { text = r.Metadata.Title },
                                fullDescription = new { text = r.Metadata.Description },
                                helpUri = $"https://pratikcghag.github.io/SqlMigrationGuard/#{r.Metadata.Id}",
                                help = new { text = r.Metadata.Remediation },
                                properties = new { lockImpact = r.Metadata.LockImpact }
                            })
                        }
                    },
                    results = report.Findings.Select(f => new
                    {
                        ruleId = f.RuleId,
                        level = f.Severity switch
                        {
                            Severity.Error => "error",
                            Severity.Warning => "warning",
                            _ => "note"
                        },
                        message = new { text = $"{f.Message} Remediation: {f.Remediation}" },
                        properties = new
                        {
                            lockImpact = f.LockImpact,
                            migrationId = f.MigrationId,
                            targetTable = f.TargetTable
                        },
                        locations = new[]
                        {
                            new
                            {
                                physicalLocation = new
                                {
                                    artifactLocation = new { uri = f.FilePath.Replace('\\', '/') },
                                    region = new { startLine = f.LineNumber }
                                }
                            }
                        }
                    })
                }
            }
        };

        return JsonSerializer.Serialize(sarif, PrettyJson);
    }

    public static string FormatHtml(AnalysisReport report)
    {
        var riskScore = Math.Min(100, report.ErrorCount * 25 + report.WarningCount * 10 + report.InfoCount * 2);
        var riskLabel = riskScore >= 50 ? "HIGH RISK" : riskScore > 0 ? "MEDIUM RISK" : "SAFE TO DEPLOY";
        var riskColor = riskScore >= 50 ? "#ef4444" : riskScore > 0 ? "#f59e0b" : "#22c55e";

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.AppendLine("<title>SqlMigrationGuard v4.2.0 Risk Report</title>");
        sb.AppendLine("<style>body{font-family:system-ui,-apple-system,sans-serif;background:#0b1120;color:#e2e8f0;margin:0;padding:32px;line-height:1.55} .wrap{max-width:1080px;margin:0 auto} .cards{display:grid;grid-template-columns:repeat(4,1fr);gap:16px;margin:24px 0} .card{background:#111827;border:1px solid #1f2937;border-radius:12px;padding:18px} .num{font-size:28px;font-weight:700} .badge{display:inline-block;padding:2px 9px;border-radius:999px;font-size:12px;font-weight:700} .err{background:#7f1d1d;color:#fecaca} .warn{background:#78350f;color:#fde68a} .info{background:#1e3a8a;color:#bfdbfe} .lock{background:#1e293b;color:#f8fafc;border:1px solid #334155;margin-left:6px;font-weight:600} .mig{background:#0f172a;color:#38bdf8;border:1px solid #0369a1;margin-left:6px} .filters{display:flex;gap:8px;margin-bottom:16px;flex-wrap:wrap} .fbtn{background:#111827;color:#cbd5e1;border:1px solid #334155;border-radius:999px;padding:6px 14px;cursor:pointer;font-size:13px;font-weight:600} .fbtn.active{background:#38bdf8;color:#0b1120;border-color:#38bdf8} .item{background:#111827;border:1px solid #1f2937;border-radius:12px;padding:18px;margin-bottom:14px} .codewrap{position:relative} .copybtn{position:absolute;top:8px;right:8px;background:#1e293b;color:#e2e8f0;border:1px solid #334155;border-radius:6px;padding:3px 9px;font-size:11px;cursor:pointer} pre{background:#020617;border:1px solid #1e293b;border-radius:8px;padding:12px;overflow-x:auto;font-size:13px} details{margin-top:10px} summary{cursor:pointer;color:#38bdf8;font-weight:600}</style></head><body><div class=\"wrap\">");
        sb.AppendLine($"<h1>SqlMigrationGuard v4.2.0 Report <span class=\"badge\" style=\"background:{riskColor};color:#0b1120;margin-left:8px\">{riskLabel} ({riskScore}/100)</span></h1>");
        sb.AppendLine($"<div class=\"cards\"><div class=\"card\"><div>Scanned Files</div><div class=\"num\">{report.ScannedFiles.Count}</div></div><div class=\"card\"><div>Errors</div><div class=\"num\" style=\"color:#f87171\">{report.ErrorCount}</div></div><div class=\"card\"><div>Warnings</div><div class=\"num\" style=\"color:#fbbf24\">{report.WarningCount}</div></div><div class=\"card\"><div>Info</div><div class=\"num\" style=\"color:#60a5fa\">{report.InfoCount}</div></div></div>");

        if (report.Findings.Count == 0)
        {
            sb.AppendLine("<div class=\"item\" style=\"border-color:#22c55e\"><strong>PASS:</strong> No SQL Server, PostgreSQL, or EF Core migration hazards detected.</div>");
        }
        else
        {
            sb.AppendLine($"<div class=\"filters\"><button class=\"fbtn active\" onclick=\"filterItems('all',this)\">All ({report.Findings.Count})</button><button class=\"fbtn\" onclick=\"filterItems('error',this)\">Errors ({report.ErrorCount})</button><button class=\"fbtn\" onclick=\"filterItems('warning',this)\">Warnings ({report.WarningCount})</button><button class=\"fbtn\" onclick=\"filterItems('info',this)\">Info ({report.InfoCount})</button></div>");
            foreach (var f in report.Findings)
            {
                var sevKey = f.Severity.ToString().ToLowerInvariant();
                var cls = f.Severity == Severity.Error ? "err" : f.Severity == Severity.Warning ? "warn" : "info";
                var plan = ExpandContractPlanner.BuildPlanForFinding(f);
                var lockPill = !string.IsNullOrWhiteSpace(f.LockImpact)
                    ? $" <span class=\"badge lock\">{WebUtility.HtmlEncode(f.LockImpact)}</span>"
                    : string.Empty;
                var migPill = !string.IsNullOrWhiteSpace(f.MigrationId)
                    ? $" <span class=\"badge mig\">Migration: {WebUtility.HtmlEncode(f.MigrationId)}</span>"
                    : string.Empty;

                sb.AppendLine($"<div class=\"item\" data-sev=\"{sevKey}\">");
                sb.AppendLine($"<div><span class=\"badge {cls}\">{f.Severity.ToString().ToUpperInvariant()}</span> <strong>{WebUtility.HtmlEncode(f.RuleId)}</strong>: {WebUtility.HtmlEncode(f.Title)}{lockPill}{migPill}</div>");
                sb.AppendLine($"<div style=\"color:#94a3b8;font-size:13px;margin-top:4px\">{WebUtility.HtmlEncode(f.FilePath)}:{f.LineNumber}</div>");
                sb.AppendLine($"<p>{WebUtility.HtmlEncode(f.Message)}</p>");
                if (!string.IsNullOrWhiteSpace(f.CodeSnippet))
                    sb.AppendLine($"<pre><code>{WebUtility.HtmlEncode(f.CodeSnippet)}</code></pre>");
                sb.AppendLine("<details><summary>Zero-Downtime Expand-Contract Plan</summary>");
                foreach (var phase in plan.Phases)
                {
                    sb.AppendLine($"<p><strong>{WebUtility.HtmlEncode(phase.Phase)}:</strong> {WebUtility.HtmlEncode(phase.Goal)}</p>");
                    if (!string.IsNullOrWhiteSpace(phase.Example))
                        sb.AppendLine($"<div class=\"codewrap\"><button class=\"copybtn\" onclick=\"copyCode(this)\">Copy</button><pre><code>{WebUtility.HtmlEncode(phase.Example)}</code></pre></div>");
                }
                sb.AppendLine("</details></div>");
            }
            sb.AppendLine("<script>function filterItems(s,b){document.querySelectorAll('.fbtn').forEach(x=>x.classList.remove('active'));b.classList.add('active');document.querySelectorAll('.item[data-sev]').forEach(el=>{el.style.display=(s==='all'||el.dataset.sev===s)?'':'none';});}function copyCode(btn){const code=btn.parentElement.querySelector('code').innerText;navigator.clipboard.writeText(code);btn.innerText='Copied';setTimeout(()=>btn.innerText='Copy',1500);}</script>");
        }

        sb.AppendLine("</div></body></html>");
        return sb.ToString();
    }

    private static string EscapePipe(string input) => input.Replace("|", "\\|");

    private static string SanitizeAzDoProperty(string input) =>
        input.Replace(";", "%3B").Replace("\r", "").Replace("\n", "");

    private static string SanitizeAzDoMessage(string input) =>
        input.Replace("\r", " ").Replace("\n", " ");
}
