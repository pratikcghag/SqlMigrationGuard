using System.Text.Json;
using SqlMigrationGuard.Cli.Formatters;
using SqlMigrationGuard.Cli.Mcp;
using SqlMigrationGuard.Core.Analyzers;
using SqlMigrationGuard.Core.Configuration;
using SqlMigrationGuard.Core.Models;
using SqlMigrationGuard.Core.Planning;
using SqlMigrationGuard.Core.Rules;

var analyzer = new MigrationAnalyzer();

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    PrintHelp();
    return 0;
}

if (args[0] is "-v" or "--version")
{
    Console.WriteLine("SqlMigrationGuard 4.2.0");
    return 0;
}

var command = args[0].ToLowerInvariant();

switch (command)
{
    case "rules":
        Console.WriteLine($"SqlMigrationGuard Safety Rules ({RuleCatalog.All.Count} AST-backed rules):");
        Console.WriteLine();
        foreach (var rule in RuleCatalog.All)
        {
            var m = rule.Metadata;
            Console.WriteLine($"{m.Id} [{m.DefaultSeverity}] ({rule.SupportedDialect}) {m.Title}");
            if (!string.IsNullOrWhiteSpace(m.LockImpact))
                Console.WriteLine($"  Lock Impact: {m.LockImpact}");
            Console.WriteLine($"  {m.Description}");
            Console.WriteLine($"  Remediation: {m.Remediation}");
            Console.WriteLine();
        }
        return 0;

    case "mcp":
        var mcpServer = new McpStdioServer(analyzer);
        await mcpServer.RunAsync(Console.In, Console.Out);
        return 0;

    case "baseline":
        return RunBaseline(args[1..], analyzer);

    case "plan":
        return RunPlan(args[1..], analyzer);

    case "init":
        return RunInit(args[1..]);

    case "scan":
        return RunScan(args[1..], analyzer);

    default:
        return RunScan(args, analyzer);
}

static int RunScan(string[] scanArgs, MigrationAnalyzer analyzer)
{
    if (scanArgs.Length == 0)
    {
        Console.Error.WriteLine("Error: Missing target path. Usage: sqlguard scan <path> [--diff-base <ref>] [--config <file>] [--baseline <file>] [--no-baseline] [--engine <edition>] [--dialect all|sqlserver|postgresql] [--format text|json|markdown|pr-comment|sarif|html|azdo] [--fail-on error|warning|none]");
        return 2;
    }

    var targetPath = ".";
    var startIdx = 0;
    if (!scanArgs[0].StartsWith('-'))
    {
        targetPath = scanArgs[0];
        startIdx = 1;
    }

    var format = "text";
    var failOn = "error";
    string? outputFile = null;
    string? diffBase = null;
    string? configPath = null;
    string? dialectOverride = null;
    string? engineOverride = null;
    string? baselineOverride = null;
    var applyBaseline = true;

    for (var i = startIdx; i < scanArgs.Length; i++)
    {
        switch (scanArgs[i])
        {
            case "--format" or "-f" when i + 1 < scanArgs.Length:
                format = scanArgs[++i];
                break;
            case "--fail-on" when i + 1 < scanArgs.Length:
                failOn = scanArgs[++i];
                break;
            case "--output" or "-o" when i + 1 < scanArgs.Length:
                outputFile = scanArgs[++i];
                break;
            case "--diff-base" when i + 1 < scanArgs.Length:
                diffBase = scanArgs[++i];
                break;
            case "--config" or "-c" when i + 1 < scanArgs.Length:
                configPath = scanArgs[++i];
                break;
            case "--dialect" or "-d" when i + 1 < scanArgs.Length:
                dialectOverride = scanArgs[++i];
                break;
            case "--engine" or "-e" when i + 1 < scanArgs.Length:
                engineOverride = scanArgs[++i];
                break;
            case "--baseline" or "-b" when i + 1 < scanArgs.Length:
                baselineOverride = scanArgs[++i];
                break;
            case "--no-baseline":
                applyBaseline = false;
                break;
        }
    }

    try
    {
        var config = BuildConfig(targetPath, configPath, dialectOverride, engineOverride, baselineOverride);
        var report = !string.IsNullOrWhiteSpace(diffBase)
            ? analyzer.AnalyzeGitDiff(targetPath, diffBase, config, applyBaseline)
            : analyzer.AnalyzePath(targetPath, config, applyBaseline);

        var formatted = ReportFormatter.Format(report, format);

        if (!string.IsNullOrWhiteSpace(outputFile))
        {
            File.WriteAllText(outputFile, formatted);
        }
        else
        {
            Console.Write(formatted);
        }

        if (failOn.Equals("none", StringComparison.OrdinalIgnoreCase))
            return 0;

        var threshold = failOn.Equals("warning", StringComparison.OrdinalIgnoreCase)
            ? Severity.Warning
            : Severity.Error;

        return report.ShouldFail(threshold) ? 1 : 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Error: {ex.Message}");
        return 2;
    }
}

static int RunBaseline(string[] baseArgs, MigrationAnalyzer analyzer)
{
    var targetPath = ".";
    var startIdx = 0;
    if (baseArgs.Length > 0 && !baseArgs[0].StartsWith('-'))
    {
        targetPath = baseArgs[0];
        startIdx = 1;
    }

    string? outputFile = null;
    string? configPath = null;
    string? dialectOverride = null;
    string? engineOverride = null;

    for (var i = startIdx; i < baseArgs.Length; i++)
    {
        switch (baseArgs[i])
        {
            case "--output" or "-o" when i + 1 < baseArgs.Length:
                outputFile = baseArgs[++i];
                break;
            case "--config" or "-c" when i + 1 < baseArgs.Length:
                configPath = baseArgs[++i];
                break;
            case "--dialect" or "-d" when i + 1 < baseArgs.Length:
                dialectOverride = baseArgs[++i];
                break;
            case "--engine" or "-e" when i + 1 < baseArgs.Length:
                engineOverride = baseArgs[++i];
                break;
        }
    }

    try
    {
        var config = BuildConfig(targetPath, configPath, dialectOverride, engineOverride, baselineOverride: null);
        var report = analyzer.AnalyzePath(targetPath, config, applyBaseline: false);

        var baseDir = File.Exists(targetPath)
            ? Path.GetDirectoryName(Path.GetFullPath(targetPath)) ?? Directory.GetCurrentDirectory()
            : Path.GetFullPath(targetPath);

        outputFile ??= Path.Combine(baseDir, BaselineStore.DefaultFileName);
        var storeBaseDir = Path.GetDirectoryName(Path.GetFullPath(outputFile)) ?? baseDir;

        var store = BaselineStore.CreateFromReport(report, storeBaseDir);
        store.SaveToFile(outputFile);

        Console.WriteLine($"Created baseline {outputFile} ({store.Entries.Count} historical finding(s) across {report.ScannedFiles.Count} migration file(s)).");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Error: {ex.Message}");
        return 2;
    }
}

static int RunPlan(string[] planArgs, MigrationAnalyzer analyzer)
{
    var targetPath = ".";
    var startIdx = 0;
    if (planArgs.Length > 0 && !planArgs[0].StartsWith('-'))
    {
        targetPath = planArgs[0];
        startIdx = 1;
    }

    var format = "markdown";
    string? diffBase = null;
    string? configPath = null;
    string? dialectOverride = null;
    string? engineOverride = null;

    for (var i = startIdx; i < planArgs.Length; i++)
    {
        switch (planArgs[i])
        {
            case "--format" or "-f" when i + 1 < planArgs.Length:
                format = planArgs[++i];
                break;
            case "--diff-base" when i + 1 < planArgs.Length:
                diffBase = planArgs[++i];
                break;
            case "--config" or "-c" when i + 1 < planArgs.Length:
                configPath = planArgs[++i];
                break;
            case "--dialect" or "-d" when i + 1 < planArgs.Length:
                dialectOverride = planArgs[++i];
                break;
            case "--engine" or "-e" when i + 1 < planArgs.Length:
                engineOverride = planArgs[++i];
                break;
        }
    }

    try
    {
        var config = BuildConfig(targetPath, configPath, dialectOverride, engineOverride, baselineOverride: null);
        var report = !string.IsNullOrWhiteSpace(diffBase)
            ? analyzer.AnalyzeGitDiff(targetPath, diffBase, config)
            : analyzer.AnalyzePath(targetPath, config);

        var plans = ExpandContractPlanner.BuildPlans(report);
        if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine(JsonSerializer.Serialize(plans, new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            }));
        }
        else
        {
            Console.Write(ExpandContractPlanner.FormatPlansMarkdown(plans));
        }

        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Error: {ex.Message}");
        return 2;
    }
}

static int RunInit(string[] initArgs)
{
    var dialect = "all";
    var engine = "azure-sql";
    var includeGithubAction = false;
    var includeAzurePipelines = false;
    var force = false;
    var targetDir = Directory.GetCurrentDirectory();

    for (var i = 0; i < initArgs.Length; i++)
    {
        switch (initArgs[i])
        {
            case "--dialect" or "-d" when i + 1 < initArgs.Length:
                dialect = initArgs[++i].ToLowerInvariant();
                break;
            case "--engine" or "-e" when i + 1 < initArgs.Length:
                engine = initArgs[++i].ToLowerInvariant();
                break;
            case "--github-action":
                includeGithubAction = true;
                break;
            case "--azure-pipelines" or "--azdo":
                includeAzurePipelines = true;
                break;
            case "--force":
                force = true;
                break;
            case "--dir" when i + 1 < initArgs.Length:
                targetDir = initArgs[++i];
                break;
        }
    }

    var configPath = Path.Combine(targetDir, ".sqlguard.json");
    if (!File.Exists(configPath) || force)
    {
        var starterConfig = $$"""
            {
              "dialect": "{{dialect}}",
              "engineEdition": "{{engine}}",
              "protectedTables": [],
              "excludePaths": ["Migrations/Archive", "TestData"],
              "rules": {
                "SMG001": "error",
                "SMG002": "error",
                "SMG004": "error",
                "SMG024": "error",
                "SMG013": "info",
                "SMG014": "info"
              }
            }
            """;
        Directory.CreateDirectory(targetDir);
        File.WriteAllText(configPath, starterConfig + Environment.NewLine);
        Console.WriteLine($"Created {configPath}");
    }
    else
    {
        Console.WriteLine($"Skipped {configPath} (already exists; pass --force to overwrite)");
    }

    if (includeGithubAction)
    {
        var workflowDir = Path.Combine(targetDir, ".github", "workflows");
        var workflowPath = Path.Combine(workflowDir, "sqlguard.yml");
        if (!File.Exists(workflowPath) || force)
        {
            Directory.CreateDirectory(workflowDir);
            var workflow = """
                name: SQL Migration Guard

                on:
                  pull_request:
                    paths:
                      - '**/*.sql'
                      - '**/Migrations/**/*.cs'

                permissions:
                  contents: read
                  pull-requests: write
                  security-events: write

                jobs:
                  migration-safety:
                    runs-on: ubuntu-latest
                    steps:
                      - uses: actions/checkout@v4
                        with:
                          fetch-depth: 0

                      - name: Run SqlMigrationGuard
                        id: sqlguard
                        uses: pratikcghag/SqlMigrationGuard@v4
                        with:
                          path: '.'
                          diff-base: origin/${{ github.base_ref }}
                          fail-on: error
                          upload-sarif: 'true'
                          comment-on-pr: 'true'

                      - name: Upload SARIF to GitHub Code Scanning
                        if: always()
                        uses: github/codeql-action/upload-sarif@v3
                        with:
                          sarif_file: ${{ steps.sqlguard.outputs.sarif-file }}
                """;
            File.WriteAllText(workflowPath, workflow + Environment.NewLine);
            Console.WriteLine($"Created {workflowPath}");
        }
        else
        {
            Console.WriteLine($"Skipped {workflowPath} (already exists; pass --force to overwrite)");
        }
    }

    if (includeAzurePipelines)
    {
        var azdoPath = Path.Combine(targetDir, "azure-pipelines.sqlguard.yml");
        if (!File.Exists(azdoPath) || force)
        {
            Directory.CreateDirectory(targetDir);
            var azdo = """
                trigger: none

                pr:
                  branches:
                    include:
                      - main
                  paths:
                    include:
                      - '**/*.sql'
                      - '**/Migrations/**/*.cs'

                pool:
                  vmImage: 'ubuntu-latest'

                steps:
                  - checkout: self
                    fetchDepth: 0

                  - task: UseDotNet@2
                    displayName: 'Setup .NET SDK'
                    inputs:
                      packageType: 'sdk'
                      version: '10.0.x'

                  - script: |
                      dotnet tool update -g SqlMigrationGuard
                      export PATH="$PATH:$HOME/.dotnet/tools"
                      sqlguard scan . --diff-base origin/$(System.PullRequest.TargetBranchName) --format azdo --fail-on error
                    displayName: 'Run SqlMigrationGuard Safety Gate'
                """;
            File.WriteAllText(azdoPath, azdo + Environment.NewLine);
            Console.WriteLine($"Created {azdoPath}");
        }
        else
        {
            Console.WriteLine($"Skipped {azdoPath} (already exists; pass --force to overwrite)");
        }
    }

    return 0;
}

static SqlGuardConfig BuildConfig(
    string targetPath,
    string? configPath,
    string? dialectOverride,
    string? engineOverride,
    string? baselineOverride)
{
    var config = SqlGuardConfig.DiscoverOrDefault(targetPath, configPath);

    if (!string.IsNullOrWhiteSpace(dialectOverride)
        || !string.IsNullOrWhiteSpace(engineOverride)
        || !string.IsNullOrWhiteSpace(baselineOverride))
    {
        config = new SqlGuardConfig
        {
            Dialect = string.IsNullOrWhiteSpace(dialectOverride)
                ? config.Dialect
                : dialectOverride.ToLowerInvariant() switch
                {
                    "sqlserver" or "tsql" or "mssql" => DatabaseDialect.SqlServer,
                    "postgresql" or "postgres" or "pg" => DatabaseDialect.PostgreSql,
                    _ => DatabaseDialect.All
                },
            EngineEdition = !string.IsNullOrWhiteSpace(engineOverride) ? engineOverride : config.EngineEdition,
            BaselinePath = !string.IsNullOrWhiteSpace(baselineOverride) ? baselineOverride : config.BaselinePath,
            ProtectedTables = config.ProtectedTables,
            ExcludePaths = config.ExcludePaths,
            Rules = config.Rules
        };
    }

    return config;
}

static void PrintHelp()
{
    Console.WriteLine("""
        SqlMigrationGuard 4.2.0: Roslyn + ScriptDom Enterprise Migration Safety CLI, Lock-Impact & Baseline Engine, Planner & MCP Server

        Usage:
          sqlguard scan <path> [options]       Scan EF Core (.cs), SQL (.sql), and --idempotent deployment scripts
          sqlguard baseline <path> [options]   Snapshot existing historical findings into .sqlguard.baseline.json
          sqlguard plan <path> [options]       Generate zero-downtime Expand-Contract plans for detected hazards
          sqlguard init [options]              Scaffold .sqlguard.json (and optional GitHub Actions / Azure Pipelines workflows)
          sqlguard rules                       List all 28 safety rules (SMG001-SMG028) with DB Lock-Impact metadata
          sqlguard mcp                         Start the JSON-RPC 2.0 stdio MCP server for AI coding agents

        Options for scan / plan:
          --diff-base <git-ref>                Scan only newly added/modified migrations vs <git-ref> (e.g. origin/main)
          -c, --config <file>                  Path to .sqlguard.json config file (auto-discovered by default)
          -b, --baseline <file>                Path to .sqlguard.baseline.json (auto-discovered by default)
          --no-baseline                        Ignore any discovered .sqlguard.baseline.json file
          -d, --dialect <dialect>              Filter rules by dialect: all, sqlserver, postgresql (default: all)
          -e, --engine <edition>               Target engine edition: azure-sql, sqlserver-standard, postgresql-16
          -f, --format <fmt>                   Output format: text, json, markdown, pr-comment, sarif, html, azdo
          --fail-on <level>                    Exit code 1 threshold: error, warning, none (default: error)
          -o, --output <file>                  Write report to file instead of stdout

        Options for init:
          -d, --dialect <dialect>              Default dialect in .sqlguard.json: all, sqlserver, postgresql
          -e, --engine <edition>               Default engineEdition in .sqlguard.json (default: azure-sql)
          --github-action                      Also generate .github/workflows/sqlguard.yml (PR diff + sticky PR comment + SARIF)
          --azure-pipelines                    Also generate azure-pipelines.sqlguard.yml (PR diff + ##vso[task.logissue] annotations)
          --force                              Overwrite existing config/workflow files
        """);
}
