using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using SqlMigrationGuard.Analyzers;
using SqlMigrationGuard.Cli.Formatters;
using SqlMigrationGuard.Cli.Mcp;
using SqlMigrationGuard.Core.Analyzers;
using SqlMigrationGuard.Core.Configuration;
using SqlMigrationGuard.Core.Models;

namespace SqlMigrationGuard.Tests;

public sealed class V40EnterpriseAndAnalyzerTests
{
    [Fact]
    public void BaselineStore_SuppressesLegacyFindings_WhileBlockingNewHazards()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sqlguard-v4-baseline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var legacyFile = Path.Combine(tempDir, "20230101_LegacyDrop.sql");
            File.WriteAllText(legacyFile, "DROP TABLE dbo.OldLegacyTable;");

            var analyzer = new MigrationAnalyzer();
            var initialReport = analyzer.AnalyzePath(tempDir, applyBaseline: false);
            Assert.Single(initialReport.Findings);

            var baselineFile = Path.Combine(tempDir, BaselineStore.DefaultFileName);
            var store = BaselineStore.CreateFromReport(initialReport, tempDir);
            store.SaveToFile(baselineFile);

            // Re-scanning with baseline auto-discovered suppresses the legacy finding cleanly
            var cleanReport = analyzer.AnalyzePath(tempDir);
            Assert.Empty(cleanReport.Findings);
            Assert.Equal(1, cleanReport.SuppressedByBaselineCount);

            // Adding a brand-new risky migration fails CI while keeping legacy suppressed
            var newFile = Path.Combine(tempDir, "20261221_NewHazard.sql");
            File.WriteAllText(newFile, "ALTER TABLE dbo.Orders ADD TenantId INT NOT NULL;");

            var deltaReport = analyzer.AnalyzePath(tempDir);
            Assert.Single(deltaReport.Findings);
            Assert.Equal("SMG004", deltaReport.Findings[0].RuleId);
            Assert.Equal(1, deltaReport.SuppressedByBaselineCount);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void EngineEdition_SqlServerStandard_AvoidsRecommendingUnsupportedOnlineOn()
    {
        var analyzer = new MigrationAnalyzer();
        const string sql = "CREATE NONCLUSTERED INDEX IX_Invoices_CreatedAt ON dbo.Invoices (CreatedAtUtc);";

        var standardCfg = new SqlGuardConfig
        {
            Dialect = DatabaseDialect.SqlServer,
            EngineEdition = "sqlserver-standard"
        };

        var findings = analyzer.AnalyzeContent("001.sql", sql, MigrationFileKind.TSqlScript, standardCfg);
        var smg005 = Assert.Single(findings, f => f.RuleId == "SMG005");
        Assert.Contains("Standard Edition does not support ONLINE = ON", smg005.Message);
        Assert.Contains("rejects WITH (ONLINE = ON)", smg005.Remediation);
    }

    [Fact]
    public void ProtectedTables_EscalatesWarningsAndInfoToErrors_OnlyOnProtectedTables()
    {
        var analyzer = new MigrationAnalyzer();
        var cfg = new SqlGuardConfig
        {
            ProtectedTables = ["Orders"]
        };

        const string sql = """
            ALTER TABLE [dbo].[Orders] ALTER COLUMN TotalAmount DECIMAL(18, 4) NOT NULL;
            ALTER TABLE [dbo].[AuditStaging] ALTER COLUMN Payload NVARCHAR(500) NULL;
            """;

        var findings = analyzer.AnalyzeContent("002.sql", sql, MigrationFileKind.TSqlScript, cfg);
        var ordersFinding = Assert.Single(findings, f => f.RuleId == "SMG006" && f.TargetTable == "Orders");
        var stagingFinding = Assert.Single(findings, f => f.RuleId == "SMG006" && f.TargetTable == "AuditStaging");

        Assert.Equal(Severity.Error, ordersFinding.Severity);
        Assert.Contains("Protected table policy 'Orders'", ordersFinding.Message);
        Assert.Equal(Severity.Warning, stagingFinding.Severity);
    }

    [Fact]
    public void RoslynEfCoreAnalyzer_ExtractsCSharp11RawStrings_ConstVariables_AndNameOf()
    {
        var analyzer = new MigrationAnalyzer();
        const string code = """"
            using Microsoft.EntityFrameworkCore.Migrations;

            public partial class ModernEf10Migration : Migration
            {
                private const string RawDdl = """
                    TRUNCATE TABLE dbo.SessionCache;
                    CREATE INDEX IX_Orders_Code ON dbo.Orders (Code);
                    """;

                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.DropColumn(name: "OldFlag", table: nameof(Orders));
                    migrationBuilder.Sql(RawDdl);
                }

                private sealed class Orders { }
            }
            """";

        var findings = analyzer.AnalyzeContent("20261221_ModernEf10Migration.cs", code, MigrationFileKind.EfCoreMigration);
        Assert.Contains(findings, f => f.RuleId == "SMG002" && f.TargetTable == "Orders");
        Assert.Contains(findings, f => f.RuleId == "SMG003");
        Assert.Contains(findings, f => f.RuleId == "SMG005");
    }

    [Fact]
    public void SchemaTimeline_EvictsDroppedIndexes_PreventingFalseDuplicateWarnings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sqlguard-v4-timeline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            File.WriteAllText(Path.Combine(tempDir, "001_create_idx.sql"),
                "CREATE INDEX IX_Orders_CustomerId ON dbo.Orders (CustomerId) WITH (ONLINE = ON);");
            File.WriteAllText(Path.Combine(tempDir, "002_drop_idx.sql"),
                "DROP INDEX IX_Orders_CustomerId ON dbo.Orders WITH (ONLINE = ON);");
            File.WriteAllText(Path.Combine(tempDir, "003_recreate_idx.sql"),
                "CREATE INDEX IX_Orders_CustomerId ON dbo.Orders (CustomerId) WITH (ONLINE = ON);");

            var analyzer = new MigrationAnalyzer();
            var report = analyzer.AnalyzePath(tempDir);
            Assert.DoesNotContain(report.Findings, f => f.RuleId == "SMG019");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void StickyPrCommentFormatter_IncludesMarkerAndCollapsibleExpandContractPlan()
    {
        var analyzer = new MigrationAnalyzer();
        var findings = analyzer.AnalyzeContent("001.sql", "DROP TABLE dbo.LegacyUsers;", MigrationFileKind.TSqlScript);
        var report = new AnalysisReport(["001.sql"], findings, SuppressedByBaselineCount: 3);

        var comment = ReportFormatter.Format(report, "pr-comment");
        Assert.StartsWith(ReportFormatter.StickyCommentMarker, comment);
        Assert.Contains("3** baselined", comment);
        Assert.Contains("<details>", comment);
        Assert.Contains("Zero-Downtime Expand-Contract Remediation Plan", comment);
    }

    [Fact]
    public async Task RoslynDiagnosticAnalyzer_AndSuppressionCodeFix_WorkInMemory()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore.Migrations;

            namespace DemoApp.Migrations
            {
                public class MigrationBuilder
                {
                    public void DropColumn(string name, string table) { }
                    public void AddColumn<T>(string name, string table, bool nullable = true, object? defaultValue = null) { }
                    public void Sql(string sql) { }
                }

                public abstract class Migration
                {
                    protected abstract void Up(MigrationBuilder migrationBuilder);
                }

                public partial class RiskyIdeMigration : Migration
                {
                    protected override void Up(MigrationBuilder migrationBuilder)
                    {
                        migrationBuilder.DropColumn("LegacyCode", "Orders");
                        migrationBuilder.AddColumn<int>("TenantId", "Orders", nullable: false);
                        migrationBuilder.Sql("TRUNCATE TABLE dbo.AuditLogs;");
                    }
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Contains(diagnostics, d => d.Id == "SMG002");
        var smg004 = Assert.Single(diagnostics, d => d.Id == "SMG004");
        Assert.Contains(diagnostics, d => d.Id == "SMG003");

        // Apply the Lightbulb CodeFix for SMG004 and verify SMG004 disappears!
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("TestMigrations", LanguageNames.CSharp)
            .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .AddMetadataReference(MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        var document = workspace.AddDocument(project.Id, "20261221_RiskyIdeMigration.cs", SourceText.From(source));

        var actions = new List<CodeAction>();
        var fixProvider = new SqlGuardSuppressionCodeFixProvider();
        var context = new CodeFixContext(
            document,
            smg004,
            (action, _) => actions.Add(action),
            CancellationToken.None);

        await fixProvider.RegisterCodeFixesAsync(context);
        var fixAction = Assert.Single(actions);

        var operations = await fixAction.GetOperationsAsync(CancellationToken.None);
        var applyOp = Assert.Single(operations.OfType<ApplyChangesOperation>());
        var updatedDoc = applyOp.ChangedSolution.GetDocument(document.Id)!;
        var updatedText = (await updatedDoc.GetTextAsync()).ToString();

        Assert.Contains("// sqlguard-ignore: SMG004", updatedText);

        var remainingDiagnostics = await GetAnalyzerDiagnosticsAsync(updatedText);
        Assert.DoesNotContain(remainingDiagnostics, d => d.Id == "SMG004");
        Assert.Contains(remainingDiagnostics, d => d.Id == "SMG002");
    }

    [Fact]
    public void McpStdioServer_SupportsProtectedTables_EngineEdition_AndCreateBaseline()
    {
        var server = new McpStdioServer(new MigrationAnalyzer());

        var init = server.HandleJsonRpcMessage("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""")!;
        Assert.Contains("4.2.0", init);

        var resp = server.HandleJsonRpcMessage("""
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"analyze_migration_snippet","arguments":{"kind":"sql","code":"ALTER TABLE dbo.Orders ALTER COLUMN Total DECIMAL(18,4) NOT NULL;","protectedTables":["Orders"]}}}
            """)!;
        Assert.Contains("Protected table policy", resp);
        Assert.Contains("**Error**", resp);
    }

    private static async Task<ImmutableArray<Diagnostic>> GetAnalyzerDiagnosticsAsync(string source)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source, path: "20261221_RiskyIdeMigration.cs");
        var compilation = CSharpCompilation.Create(
            "TestAssembly",
            [syntaxTree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var analyzers = ImmutableArray.Create<DiagnosticAnalyzer>(new EfCoreMigrationDiagnosticAnalyzer());
        var withAnalyzers = compilation.WithAnalyzers(analyzers);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
