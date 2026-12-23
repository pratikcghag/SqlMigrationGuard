using System.Text.Json;
using System.Text.Json.Nodes;
using SqlMigrationGuard.Cli.Formatters;
using SqlMigrationGuard.Core.Analyzers;
using SqlMigrationGuard.Core.Configuration;
using SqlMigrationGuard.Core.Models;
using SqlMigrationGuard.Core.Planning;
using SqlMigrationGuard.Core.Rules;

namespace SqlMigrationGuard.Cli.Mcp;

/// <summary>
/// Minimal, zero-dependency JSON-RPC 2.0 Model Context Protocol (MCP) stdio server.
/// Allows Claude Code, Cursor, VS Code Copilot, and other MCP-compatible agents to run migration safety checks directly.
/// </summary>
public sealed class McpStdioServer(MigrationAnalyzer analyzer)
{
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync(ct);
            if (line is null)
                break;

            if (string.IsNullOrWhiteSpace(line))
                continue;

            var response = HandleJsonRpcMessage(line);
            if (response is not null)
            {
                await output.WriteLineAsync(response);
                await output.FlushAsync(ct);
            }
        }
    }

    public string? HandleJsonRpcMessage(string rawJson)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(rawJson);
        }
        catch (JsonException ex)
        {
            return BuildError(null, -32700, $"Parse error: {ex.Message}");
        }

        var id = root?["id"]?.DeepClone();
        var method = root?["method"]?.GetValue<string>();
        var @params = root?["params"];

        if (string.IsNullOrWhiteSpace(method))
            return BuildError(id, -32600, "Invalid Request: missing method.");

        if (method.StartsWith("notifications/", StringComparison.Ordinal))
            return null;

        return method switch
        {
            "initialize" => BuildResult(id, new
            {
                protocolVersion = "2024-11-05",
                capabilities = new { tools = new { } },
                serverInfo = new { name = "SqlMigrationGuard", version = "4.2.0" }
            }),
            "ping" => BuildResult(id, new { }),
            "tools/list" => BuildResult(id, new { tools = GetToolDefinitions() }),
            "tools/call" => HandleToolCall(id, @params),
            _ => BuildError(id, -32601, $"Method not found: {method}")
        };
    }

    private string HandleToolCall(JsonNode? id, JsonNode? @params)
    {
        var toolName = @params?["name"]?.GetValue<string>();
        var args = @params?["arguments"];

        try
        {
            string textResult = toolName switch
            {
                "scan_migration_path" => RunScanPath(args),
                "scan_git_diff" => RunScanGitDiff(args),
                "analyze_migration_snippet" => RunAnalyzeSnippet(args),
                "plan_safe_migration" => RunPlanSafeMigration(args),
                "create_migration_baseline" => RunCreateBaseline(args),
                "explain_rule" => RunExplainRule(args),
                "list_safety_rules" => RunListRules(),
                _ => throw new ArgumentException($"Unknown tool: {toolName}")
            };

            return BuildResult(id, new
            {
                content = new[]
                {
                    new { type = "text", text = textResult }
                }
            });
        }
        catch (Exception ex)
        {
            return BuildResult(id, new
            {
                isError = true,
                content = new[]
                {
                    new { type = "text", text = $"Error executing {toolName}: {ex.Message}" }
                }
            });
        }
    }

    private string RunScanPath(JsonNode? args)
    {
        var path = args?["path"]?.GetValue<string>()
            ?? throw new ArgumentException("Required argument 'path' is missing.");
        var format = args?["format"]?.GetValue<string>() ?? "markdown";
        var applyBaseline = args?["applyBaseline"]?.GetValue<bool>() ?? true;

        var report = analyzer.AnalyzePath(path, applyBaseline: applyBaseline);
        return ReportFormatter.Format(report, format);
    }

    private string RunScanGitDiff(JsonNode? args)
    {
        var repoPath = args?["repoPath"]?.GetValue<string>() ?? Directory.GetCurrentDirectory();
        var diffBase = args?["diffBase"]?.GetValue<string>() ?? "origin/main";
        var format = args?["format"]?.GetValue<string>() ?? "markdown";

        var report = analyzer.AnalyzeGitDiff(repoPath, diffBase);
        return ReportFormatter.Format(report, format);
    }

    private string RunCreateBaseline(JsonNode? args)
    {
        var path = args?["path"]?.GetValue<string>()
            ?? throw new ArgumentException("Required argument 'path' is missing.");
        var outputFile = args?["outputPath"]?.GetValue<string>();

        var report = analyzer.AnalyzePath(path, applyBaseline: false);
        var baseDir = File.Exists(path)
            ? Path.GetDirectoryName(Path.GetFullPath(path)) ?? Directory.GetCurrentDirectory()
            : Path.GetFullPath(path);

        outputFile ??= Path.Combine(baseDir, BaselineStore.DefaultFileName);
        var storeBaseDir = Path.GetDirectoryName(Path.GetFullPath(outputFile)) ?? baseDir;

        var store = BaselineStore.CreateFromReport(report, storeBaseDir);
        store.SaveToFile(outputFile);

        return $"Created baseline at {outputFile} with {store.Entries.Count} fingerprinted historical finding(s) across {report.ScannedFiles.Count} migration file(s).";
    }

    private string RunAnalyzeSnippet(JsonNode? args)
    {
        var code = args?["code"]?.GetValue<string>()
            ?? throw new ArgumentException("Required argument 'code' is missing.");
        var kindStr = args?["kind"]?.GetValue<string>() ?? "efcore";
        var dialectStr = args?["dialect"]?.GetValue<string>() ?? "all";
        var engineStr = args?["engineEdition"]?.GetValue<string>();
        var protectedTables = ExtractStringArray(args?["protectedTables"]);

        var kind = kindStr.Equals("sql", StringComparison.OrdinalIgnoreCase)
            ? MigrationFileKind.TSqlScript
            : MigrationFileKind.EfCoreMigration;

        var config = new SqlGuardConfig
        {
            Dialect = ParseDialect(dialectStr),
            EngineEdition = engineStr,
            ProtectedTables = protectedTables
        };
        var findings = analyzer.AnalyzeContent(kind == MigrationFileKind.TSqlScript ? "snippet.sql" : "SnippetMigration.cs", code, kind, config);
        var report = new AnalysisReport(["snippet"], findings);
        return ReportFormatter.Format(report, "markdown");
    }

    private string RunPlanSafeMigration(JsonNode? args)
    {
        var code = args?["code"]?.GetValue<string>()
            ?? throw new ArgumentException("Required argument 'code' is missing.");
        var kindStr = args?["kind"]?.GetValue<string>() ?? "efcore";
        var dialectStr = args?["dialect"]?.GetValue<string>() ?? "all";
        var engineStr = args?["engineEdition"]?.GetValue<string>();
        var protectedTables = ExtractStringArray(args?["protectedTables"]);

        var kind = kindStr.Equals("sql", StringComparison.OrdinalIgnoreCase)
            ? MigrationFileKind.TSqlScript
            : MigrationFileKind.EfCoreMigration;

        var config = new SqlGuardConfig
        {
            Dialect = ParseDialect(dialectStr),
            EngineEdition = engineStr,
            ProtectedTables = protectedTables
        };
        var findings = analyzer.AnalyzeContent(kind == MigrationFileKind.TSqlScript ? "snippet.sql" : "SnippetMigration.cs", code, kind, config);
        var report = new AnalysisReport(["snippet"], findings);
        var plans = ExpandContractPlanner.BuildPlans(report);
        return ExpandContractPlanner.FormatPlansMarkdown(plans);
    }

    private static List<string> ExtractStringArray(JsonNode? node)
    {
        if (node is not JsonArray arr)
            return [];

        var list = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            var s = item?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(s))
                list.Add(s);
        }
        return list;
    }

    private static string RunExplainRule(JsonNode? args)
    {
        var ruleId = args?["ruleId"]?.GetValue<string>()
            ?? throw new ArgumentException("Required argument 'ruleId' is missing.");
        var rule = RuleCatalog.FindById(ruleId)
            ?? throw new ArgumentException($"Unknown rule ID: {ruleId}");

        var sampleFinding = new MigrationFinding(
            rule.Metadata.Id, rule.Metadata.DefaultSeverity, "example", 1,
            rule.Metadata.Title, rule.Metadata.Description, rule.Metadata.Remediation, string.Empty,
            LockImpact: rule.Metadata.LockImpact);
        var plan = ExpandContractPlanner.BuildPlanForFinding(sampleFinding);

        return JsonSerializer.Serialize(new
        {
            rule.Metadata.Id,
            severity = rule.Metadata.DefaultSeverity.ToString().ToLowerInvariant(),
            dialect = rule.SupportedDialect.ToString().ToLowerInvariant(),
            lockImpact = rule.Metadata.LockImpact,
            rule.Metadata.Title,
            rule.Metadata.Description,
            rule.Metadata.Remediation,
            expandContractPhases = plan.Phases
        }, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
    }

    private static DatabaseDialect ParseDialect(string dialect) =>
        dialect.ToLowerInvariant() switch
        {
            "sqlserver" or "tsql" or "mssql" => DatabaseDialect.SqlServer,
            "postgresql" or "postgres" or "pg" => DatabaseDialect.PostgreSql,
            _ => DatabaseDialect.All
        };

    private static string RunListRules() =>
        JsonSerializer.Serialize(RuleCatalog.All.Select(r => new
        {
            r.Metadata.Id,
            severity = r.Metadata.DefaultSeverity.ToString().ToLowerInvariant(),
            dialect = r.SupportedDialect.ToString().ToLowerInvariant(),
            lockImpact = r.Metadata.LockImpact,
            r.Metadata.Title,
            r.Metadata.Description,
            r.Metadata.Remediation
        }), new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

    private static object[] GetToolDefinitions() =>
    [
        new
        {
            name = "scan_migration_path",
            description = "Scans a file or directory of EF Core (.cs), SQL (.sql), and --idempotent deployment scripts for production hazards (respects .sqlguard.json and .sqlguard.baseline.json).",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "File or directory path to scan." },
                    format = new { type = "string", description = "Output format: markdown, pr-comment, text, json, sarif, html, or azdo (default: markdown)." },
                    applyBaseline = new { type = "boolean", description = "Whether to apply discovered .sqlguard.baseline.json (default: true)." }
                },
                required = new[] { "path" }
            }
        },
        new
        {
            name = "scan_git_diff",
            description = "Scans only newly added or modified migration files compared against a git base ref (e.g. origin/main).",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    repoPath = new { type = "string", description = "Path to git repository (defaults to current directory)." },
                    diffBase = new { type = "string", description = "Git base ref to diff against (default: origin/main)." },
                    format = new { type = "string", description = "Output format: markdown, pr-comment, text, json, sarif, or azdo (default: markdown)." }
                }
            }
        },
        new
        {
            name = "analyze_migration_snippet",
            description = "Analyzes a raw EF Core C# migration, SQL snippet, or --idempotent deployment script for destructive or locking hazards with optional engine-edition and protected-table policies.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    code = new { type = "string", description = "Raw EF Core migration C# code or SQL script." },
                    kind = new { type = "string", description = "Snippet type: 'efcore' or 'sql' (default: efcore)." },
                    dialect = new { type = "string", description = "Database dialect: 'all', 'sqlserver', or 'postgresql' (default: all)." },
                    engineEdition = new { type = "string", description = "Optional target engine edition: 'azure-sql', 'sqlserver-standard', 'postgresql-16', etc." },
                    protectedTables = new { type = "array", items = new { type = "string" }, description = "Optional high-traffic tables where warnings escalate to errors." }
                },
                required = new[] { "code" }
            }
        },
        new
        {
            name = "plan_safe_migration",
            description = "Analyzes an EF Core C# or SQL migration snippet and returns step-by-step zero-downtime Expand-Backfill-Contract remediation plans.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    code = new { type = "string", description = "Raw EF Core migration C# code or SQL script." },
                    kind = new { type = "string", description = "Snippet type: 'efcore' or 'sql' (default: efcore)." },
                    dialect = new { type = "string", description = "Database dialect: 'all', 'sqlserver', or 'postgresql' (default: all)." },
                    engineEdition = new { type = "string", description = "Optional target engine edition: 'azure-sql', 'sqlserver-standard', 'postgresql-16', etc." },
                    protectedTables = new { type = "array", items = new { type = "string" }, description = "Optional high-traffic tables where warnings escalate to errors." }
                },
                required = new[] { "code" }
            }
        },
        new
        {
            name = "create_migration_baseline",
            description = "Snapshots existing legacy migration findings into a .sqlguard.baseline.json file for brownfield repository onboarding.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Directory or file path of existing migrations to baseline." },
                    outputPath = new { type = "string", description = "Optional path for .sqlguard.baseline.json (defaults to <path>/.sqlguard.baseline.json)." }
                },
                required = new[] { "path" }
            }
        },
        new
        {
            name = "explain_rule",
            description = "Returns detailed documentation, severity, dialect, DB lock impact, and Expand-Contract remediation phases for a specific rule ID (e.g. SMG004).",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    ruleId = new { type = "string", description = "Rule ID from SMG001 through SMG028." }
                },
                required = new[] { "ruleId" }
            }
        },
        new
        {
            name = "list_safety_rules",
            description = "Lists all 28 built-in SqlMigrationGuard safety rules (SMG001-SMG028) with severities, dialects, DB lock impact, and remediation guidance.",
            inputSchema = new { type = "object", properties = new { } }
        }
    ];

    private static string BuildResult(JsonNode? id, object result)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = JsonSerializer.SerializeToNode(result, CompactJson)
        };
        return envelope.ToJsonString();
    }

    private static string BuildError(JsonNode? id, int code, string message)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        return envelope.ToJsonString();
    }
}
