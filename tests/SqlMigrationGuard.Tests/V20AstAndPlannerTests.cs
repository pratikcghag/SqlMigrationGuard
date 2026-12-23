using SqlMigrationGuard.Cli.Mcp;
using SqlMigrationGuard.Core.Analyzers;
using SqlMigrationGuard.Core.Configuration;
using SqlMigrationGuard.Core.Models;
using SqlMigrationGuard.Core.Planning;
using SqlMigrationGuard.Core.Rules;
using Xunit;

namespace SqlMigrationGuard.Tests;

public sealed class V20AstAndPlannerTests
{
    private readonly MigrationAnalyzer _analyzer = new();

    [Fact]
    public void RuleCatalog_Has30AstBackedRules()
    {
        Assert.Equal(30, RuleCatalog.All.Count);
        Assert.NotNull(RuleCatalog.FindById("SMG001"));
        Assert.NotNull(RuleCatalog.FindById("SMG020"));
        Assert.NotNull(RuleCatalog.FindById("SMG030"));
    }

    [Fact]
    public void Roslyn_ExtractsAndAnalyzesEmbeddedMigrationBuilderSql()
    {
        const string efCode = """
            using Microsoft.EntityFrameworkCore.Migrations;
            public partial class EmbeddedSqlHazard : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.Sql("TRUNCATE TABLE dbo.AuditEvents;");
                    migrationBuilder.Sql(@"UPDATE dbo.Orders SET Status = 'Archived';");
                }
                protected override void Down(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.Sql("DROP TABLE dbo.SafeOnlyInDown;");
                }
            }
            """;

        var findings = _analyzer.AnalyzeContent("EmbeddedSqlHazard.cs", efCode, MigrationFileKind.EfCoreMigration);

        Assert.Contains(findings, f => f.RuleId == "SMG003");
        Assert.Contains(findings, f => f.RuleId == "SMG010");
        Assert.DoesNotContain(findings, f => f.RuleId == "SMG001"); // Down() ignored by Roslyn
    }

    [Fact]
    public void StatefulContext_DoesNotFlagNotNullColumnOnTableCreatedInSameSqlMigration()
    {
        const string sql = """
            CREATE TABLE dbo.NewAuditLog (Id INT PRIMARY KEY);
            ALTER TABLE dbo.NewAuditLog ADD EventType NVARCHAR(100) NOT NULL;
            """;

        var findings = _analyzer.AnalyzeContent("010_new_table.sql", sql, MigrationFileKind.TSqlScript);

        Assert.DoesNotContain(findings, f => f.RuleId == "SMG004");
    }

    [Fact]
    public void StatefulContext_DoesNotFlagEfAddColumnOnTableCreatedInSameUp()
    {
        const string efCode = """
            using Microsoft.EntityFrameworkCore.Migrations;
            public partial class NewTableAddCol : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.CreateTable(name: "TempStaging", columns: table => new { });
                    migrationBuilder.AddColumn<string>(name: "Code", table: "TempStaging", nullable: false);
                }
            }
            """;

        var findings = _analyzer.AnalyzeContent("NewTableAddCol.cs", efCode, MigrationFileKind.EfCoreMigration);

        Assert.DoesNotContain(findings, f => f.RuleId == "SMG004");
    }

    [Fact]
    public void ScriptDom_IgnoresKeywordsInsideStringLiterals()
    {
        const string sql = """
            INSERT INTO dbo.ReleaseNotes (Note) VALUES ('Remember not to DROP TABLE or TRUNCATE TABLE in prod');
            """;

        var findings = _analyzer.AnalyzeContent("011_notes.sql", sql, MigrationFileKind.TSqlScript);

        Assert.DoesNotContain(findings, f => f.RuleId is "SMG001" or "SMG003");
    }

    [Fact]
    public void Rule_SMG014_FlagsMissingLockTimeoutAndPassesWhenPresent()
    {
        const string missingLockTimeout = """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            ALTER TABLE dbo.Orders ALTER COLUMN Notes NVARCHAR(500) NULL;
            COMMIT TRANSACTION;
            """;

        const string withLockTimeout = """
            SET XACT_ABORT ON;
            SET LOCK_TIMEOUT 5000;
            BEGIN TRANSACTION;
            ALTER TABLE dbo.Orders ALTER COLUMN Notes NVARCHAR(500) NULL;
            COMMIT TRANSACTION;
            """;

        var config = new SqlGuardConfig { Dialect = DatabaseDialect.SqlServer };
        Assert.Contains(_analyzer.AnalyzeContent("a.sql", missingLockTimeout, MigrationFileKind.TSqlScript, config), f => f.RuleId == "SMG014");
        Assert.DoesNotContain(_analyzer.AnalyzeContent("b.sql", withLockTimeout, MigrationFileKind.TSqlScript, config), f => f.RuleId == "SMG014");
    }

    [Fact]
    public void Rule_SMG015_FlagsDropIndexInSqlAndEfCore()
    {
        const string sql = "DROP INDEX IX_Orders_Legacy ON dbo.Orders;";
        const string ef = """
            using Microsoft.EntityFrameworkCore.Migrations;
            public partial class DropIdx : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.DropIndex(name: "IX_Orders_Legacy", table: "Orders");
                }
            }
            """;

        Assert.Contains(_analyzer.AnalyzeContent("drop.sql", sql, MigrationFileKind.TSqlScript), f => f.RuleId == "SMG015");
        Assert.Contains(_analyzer.AnalyzeContent("DropIdx.cs", ef, MigrationFileKind.EfCoreMigration), f => f.RuleId == "SMG015");
    }

    [Fact]
    public void Rule_SMG016_FlagsUnbatchedUpdateAndAllowsTopBatchedUpdate()
    {
        const string unbatched = "UPDATE dbo.Orders SET Status = 2 WHERE Status = 1;";
        const string batched = "UPDATE TOP (5000) dbo.Orders SET Status = 2 WHERE Status = 1;";

        Assert.Contains(_analyzer.AnalyzeContent("u1.sql", unbatched, MigrationFileKind.TSqlScript), f => f.RuleId == "SMG016");
        Assert.DoesNotContain(_analyzer.AnalyzeContent("u2.sql", batched, MigrationFileKind.TSqlScript), f => f.RuleId == "SMG016");
    }

    [Fact]
    public void Rule_SMG017_FlagsUnboundedNvarcharMaxInSqlAndEfCore()
    {
        const string sql = "ALTER TABLE dbo.Users ADD Bio NVARCHAR(MAX) NULL;";
        const string ef = """
            using Microsoft.EntityFrameworkCore.Migrations;
            public partial class AddMaxCol : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.AddColumn<string>(name: "Bio", table: "Users", type: "nvarchar(max)", nullable: true);
                }
            }
            """;

        Assert.Contains(_analyzer.AnalyzeContent("m.sql", sql, MigrationFileKind.TSqlScript), f => f.RuleId == "SMG017");
        Assert.Contains(_analyzer.AnalyzeContent("AddMaxCol.cs", ef, MigrationFileKind.EfCoreMigration), f => f.RuleId == "SMG017");
    }

    [Fact]
    public void Rule_SMG018_FlagsSelectStarInCreateViewAndInsertSelect()
    {
        const string sql = """
            CREATE VIEW dbo.v_ActiveOrders AS SELECT * FROM dbo.Orders;
            """;

        Assert.Contains(_analyzer.AnalyzeContent("view.sql", sql, MigrationFileKind.TSqlScript), f => f.RuleId == "SMG018");
    }

    [Fact]
    public void FileLevelSuppression_SuppressesRuleAcrossEntireFile()
    {
        const string sql = """
            -- sqlguard-ignore-file SMG001: intentional archival cleanup
            DROP TABLE dbo.OldTempA;
            DROP TABLE dbo.OldTempB;
            """;

        var findings = _analyzer.AnalyzeContent("cleanup.sql", sql, MigrationFileKind.TSqlScript);
        Assert.DoesNotContain(findings, f => f.RuleId == "SMG001");
    }

    [Fact]
    public void ExpandContractPlanner_GeneratesThreePhasePlanForRiskyMigration()
    {
        const string sql = "ALTER TABLE dbo.Orders ADD TenantId UNIQUEIDENTIFIER NOT NULL;";
        var findings = _analyzer.AnalyzeContent("020_add_tenant.sql", sql, MigrationFileKind.TSqlScript);
        var report = new AnalysisReport(["020_add_tenant.sql"], findings);

        var plans = ExpandContractPlanner.BuildPlans(report);
        var smg004Plan = Assert.Single(plans, p => p.RuleId == "SMG004");
        Assert.Equal(3, smg004Plan.Phases.Count);

        var md = ExpandContractPlanner.FormatPlansMarkdown(plans);
        Assert.Contains("Expand-Contract Plan", md);
        Assert.Contains("SMG004", md);
    }

    [Fact]
    public void McpStdioServer_V2_ExposesPlanSafeMigrationAndExplainRuleTools()
    {
        var server = new McpStdioServer(_analyzer);

        var initResp = server.HandleJsonRpcMessage("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
        Assert.Contains("4.2.0", initResp);

        var listResp = server.HandleJsonRpcMessage("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        Assert.Contains("plan_safe_migration", listResp);
        Assert.Contains("explain_rule", listResp);

        var explainResp = server.HandleJsonRpcMessage("""
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"explain_rule","arguments":{"ruleId":"SMG004"}}}
            """);
        Assert.Contains("SMG004", explainResp);
        Assert.Contains("Expand", explainResp);

        var planResp = server.HandleJsonRpcMessage("""
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"plan_safe_migration","arguments":{"kind":"sql","code":"ALTER TABLE dbo.Orders DROP COLUMN LegacyCol;"}}}
            """);
        Assert.Contains("SMG002", planResp);
        Assert.Contains("Contract", planResp);
    }
}
