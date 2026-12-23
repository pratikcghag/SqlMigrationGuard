using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using SqlMigrationGuard.Analyzers;
using SqlMigrationGuard.Cli.Formatters;
using SqlMigrationGuard.Cli.Mcp;
using SqlMigrationGuard.Core.Analyzers;
using SqlMigrationGuard.Core.Configuration;
using SqlMigrationGuard.Core.Models;
using SqlMigrationGuard.Core.Rules;

namespace SqlMigrationGuard.Tests;

public sealed class V42EnterpriseAdoptionTests
{
    [Fact]
    public void All30Rules_HaveAccurateNonEmptyLockImpactMetadata()
    {
        Assert.Equal(30, RuleCatalog.All.Count);
        foreach (var rule in RuleCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(rule.Metadata.LockImpact),
                $"Rule {rule.Metadata.Id} is missing LockImpact metadata.");
        }
    }

    [Fact]
    public void EfCoreIdempotentSqlServerScript_AttributesFindingsToExactMigrationIds_AndIsolatesTableCreationAcrossBlocks()
    {
        const string idempotentSql = """
            IF OBJECT_ID(N'[__EFMigrationsHistory]') IS NULL
            BEGIN
                CREATE TABLE [__EFMigrationsHistory] (
                    [MigrationId] nvarchar(150) NOT NULL,
                    [ProductVersion] nvarchar(32) NOT NULL,
                    CONSTRAINT [PK___EFMigrationsHistory] PRIMARY KEY ([MigrationId])
                );
            END;
            GO

            IF NOT EXISTS (
                SELECT * FROM [__EFMigrationsHistory]
                WHERE [MigrationId] = N'20260101090000_InitialOrders'
            )
            BEGIN
                CREATE TABLE [Orders] (
                    [Id] int NOT NULL IDENTITY,
                    [Code] nvarchar(200) NULL,
                    CONSTRAINT [PK_Orders] PRIMARY KEY ([Id])
                );
                INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
                VALUES (N'20260101090000_InitialOrders', N'10.0.0');
            END;
            GO

            IF NOT EXISTS (
                SELECT * FROM [__EFMigrationsHistory]
                WHERE [MigrationId] = N'20261222143000_AddTenantAndShrinkCode'
            )
            BEGIN
                ALTER TABLE [Orders] ADD [TenantId] int NOT NULL;
                ALTER TABLE [Orders] ALTER COLUMN [Code] nvarchar(50) NULL;
                INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
                VALUES (N'20261222143000_AddTenantAndShrinkCode', N'10.0.0');
            END;
            GO
            """;

        var analyzer = new MigrationAnalyzer();
        var findings = analyzer.AnalyzeContent("deploy.sql", idempotentSql, MigrationFileKind.TSqlScript,
            new SqlGuardConfig { Dialect = DatabaseDialect.SqlServer });

        var smg004 = Assert.Single(findings, f => f.RuleId == "SMG004");
        Assert.Equal("20261222143000_AddTenantAndShrinkCode", smg004.MigrationId);
        Assert.Contains("Sch-M", smg004.LockImpact);

        var smg021 = Assert.Single(findings, f => f.RuleId == "SMG021");
        Assert.Equal("20261222143000_AddTenantAndShrinkCode", smg021.MigrationId);
    }

    [Fact]
    public void EfCoreIdempotentPostgreSqlDoEfBlock_UnwrapsDollarQuotedBody_WithExactLineAndMigrationId()
    {
        const string pgIdempotentSql = """
            CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
                "MigrationId" character varying(150) NOT NULL,
                "ProductVersion" character varying(32) NOT NULL,
                CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId")
            );

            DO $EF$
            BEGIN
                IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261222180000_DropLegacyBilling') THEN
                DROP TABLE billing_archive;
                CREATE INDEX ix_orders_status ON orders (status);
                INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
                VALUES ('20261222180000_DropLegacyBilling', '10.0.0');
                END IF;
            END $EF$;
            """;

        var analyzer = new MigrationAnalyzer();
        var findings = analyzer.AnalyzeContent("pg-deploy.sql", pgIdempotentSql, MigrationFileKind.TSqlScript,
            new SqlGuardConfig { Dialect = DatabaseDialect.PostgreSql });

        var smg001 = Assert.Single(findings, f => f.RuleId == "SMG001");
        Assert.Equal(10, smg001.LineNumber);
        Assert.Equal("20261222180000_DropLegacyBilling", smg001.MigrationId);

        var smg009 = Assert.Single(findings, f => f.RuleId == "SMG009");
        Assert.Equal(11, smg009.LineNumber);
        Assert.Equal("20261222180000_DropLegacyBilling", smg009.MigrationId);
    }

    [Fact]
    public void AzureDevOpsFormatter_AndJsonHtmlStickyFormatters_IncludeLockImpactAndMigrationId()
    {
        const string sql = """
            IF NOT EXISTS (SELECT * FROM [__EFMigrationsHistory] WHERE [MigrationId] = N'20261222_RiskyDeploy')
            BEGIN
                DROP TABLE dbo.LegacyInvoices;
                CREATE NONCLUSTERED INDEX IX_Orders_Code ON dbo.Orders (Code);
                ALTER TABLE dbo.Orders ADD Notes NVARCHAR(MAX) NULL;
                INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion]) VALUES (N'20261222_RiskyDeploy', N'10.0.0');
            END;
            """;

        var analyzer = new MigrationAnalyzer();
        var findings = analyzer.AnalyzeContent("Migrations/deploy.sql", sql, MigrationFileKind.TSqlScript,
            new SqlGuardConfig { Dialect = DatabaseDialect.SqlServer });
        var report = new AnalysisReport(["Migrations/deploy.sql"], findings);

        var azdo = ReportFormatter.Format(report, "azdo");
        Assert.Contains("##[section]SqlMigrationGuard v4.2.0 scanned 1 migration file(s)", azdo);
        Assert.Contains("##vso[task.logissue type=error;sourcepath=Migrations/deploy.sql;linenumber=3;code=SMG001;]", azdo);
        Assert.Contains("##vso[task.logissue type=warning;sourcepath=Migrations/deploy.sql;linenumber=4;code=SMG005;]", azdo);
        Assert.Contains("##[command][INFO] Migrations/deploy.sql:5", azdo);
        Assert.Contains("[MigrationId: 20261222_RiskyDeploy]", azdo);
        Assert.Contains("[Lock:", azdo);

        var json = ReportFormatter.Format(report, "json");
        using var doc = JsonDocument.Parse(json);
        var first = doc.RootElement.GetProperty("findings")[0];
        Assert.Equal("20261222_RiskyDeploy", first.GetProperty("migrationId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(first.GetProperty("lockImpact").GetString()));

        var html = ReportFormatter.Format(report, "html");
        Assert.Contains("SqlMigrationGuard v4.2.0 Report", html);
        Assert.Contains("Migration: 20261222_RiskyDeploy", html);
        Assert.Contains("filterItems('error',this)", html);
        Assert.Contains("copyCode(this)", html);

        var sticky = ReportFormatter.Format(report, "pr-comment");
        Assert.Contains("| Lock Impact |", sticky);
        Assert.Contains("20261222_RiskyDeploy", sticky);
    }

    [Fact]
    public void CrossMigrationTimeline_DetectsColumnNarrowingAcrossSqlMigrations_SMG021()
    {
        var tempDir = Directory.CreateTempSubdirectory("sqlguard-v42-narrow-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "001_create.sql"),
                "CREATE TABLE dbo.Customers (Id INT PRIMARY KEY, Email NVARCHAR(320) NOT NULL);");
            File.WriteAllText(Path.Combine(tempDir, "002_shrink.sql"),
                "ALTER TABLE dbo.Customers ALTER COLUMN Email NVARCHAR(100) NOT NULL;");

            var report = new MigrationAnalyzer().AnalyzePath(tempDir);
            var narrow = Assert.Single(report.Findings, f => f.RuleId == "SMG021");
            Assert.Contains("320", narrow.Message);
            Assert.Contains("100", narrow.Message);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    public static TheoryData<string, string, bool> V42EfCoreParityShapes => new()
    {
        // SMG021: column narrowing vs widening
        { "SMG021", """b.AlterColumn<string>(name: "Code", table: "Orders", type: "nvarchar(50)", maxLength: 50, nullable: true, oldClrType: typeof(string), oldType: "nvarchar(200)", oldMaxLength: 200);""", true },
        { "SMG021", """b.AlterColumn<string>(name: "Code", table: "Orders", type: "nvarchar(200)", maxLength: 200, nullable: true, oldClrType: typeof(string), oldType: "nvarchar(50)", oldMaxLength: 50);""", false },
        { "SMG021", """b.AlterColumn<int>(name: "Count", table: "Orders", type: "int", nullable: false, oldClrType: typeof(long), oldType: "bigint");""", true },

        // SMG022: clustered GUID PK vs sequential or nonclustered
        { "SMG022", """b.CreateTable(name: "Events", columns: table => new { Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false) }, constraints: table => { table.PrimaryKey("PK_Events", x => x.Id); });""", true },
        { "SMG022", """b.CreateTable(name: "Events", columns: table => new { Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false, defaultValueSql: "NEWSEQUENTIALID()") }, constraints: table => { table.PrimaryKey("PK_Events", x => x.Id); });""", false },
        { "SMG022", """b.CreateTable(name: "Events", columns: table => new { Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false) }, constraints: table => { table.PrimaryKey("PK_Events", x => x.Id).Annotation("SqlServer:Clustered", false); });""", false },

        // SMG025: non-deterministic default vs constant default
        { "SMG025", """b.AddColumn<Guid>(name: "RowGuid", table: "Orders", type: "uniqueidentifier", nullable: false, defaultValueSql: "NEWID()");""", true },
        { "SMG025", """b.AddColumn<DateTime>(name: "CreatedUtc", table: "Orders", type: "datetime2", nullable: false, defaultValueSql: "GETUTCDATE()");""", false },

        // SMG029: cascade delete on existing table vs Restrict / brand-new table
        { "SMG029", """b.CreateIndex("IX_Lines_OrderId", "OrderLines", "OrderId"); b.AddForeignKey(name: "FK_Lines_Orders", table: "OrderLines", column: "OrderId", principalTable: "Orders", principalColumn: "Id", onDelete: ReferentialAction.Cascade);""", true },
        { "SMG029", """b.CreateIndex("IX_Lines_OrderId", "OrderLines", "OrderId"); b.AddForeignKey(name: "FK_Lines_Orders", table: "OrderLines", column: "OrderId", principalTable: "Orders", principalColumn: "Id", onDelete: ReferentialAction.Restrict);""", false },
        { "SMG029", """b.CreateTable(name: "OrderLines", columns: table => new { Id = table.Column<int>(nullable: false), OrderId = table.Column<int>(nullable: false) }, constraints: table => { table.PrimaryKey("PK", x => x.Id); }); b.CreateIndex("IX", "OrderLines", "OrderId"); b.AddForeignKey(name: "FK", table: "OrderLines", column: "OrderId", principalTable: "Orders", principalColumn: "Id", onDelete: ReferentialAction.Cascade);""", false },

        // Embedded SQL parity in IDE Analyzer (SMG024, SMG026, SMG027)
        { "SMG024", """b.Sql("ALTER TABLE dbo.Orders NOCHECK CONSTRAINT FK_Orders_Customers;");""", true },
        { "SMG026", """b.Sql("DROP VIEW dbo.v_ActiveOrders;");""", true },
        { "SMG027", """b.Sql("ALTER INDEX IX_Orders_Code ON dbo.Orders REBUILD;");""", true }
    };

    [Theory]
    [MemberData(nameof(V42EfCoreParityShapes))]
    public async Task CliAndIdeRoslynAnalyzer_AgreeOnAllV42EfCoreRules(string ruleId, string calls, bool expected)
    {
        var source = $"public class M {{ protected void Up(MigrationBuilder b)\n{{\n{calls.Replace("; ", ";\n")}\n}} }}";
        var cli = new MigrationAnalyzer().AnalyzeContent("20261222_V42.cs", source, MigrationFileKind.EfCoreMigration);
        Assert.Equal(expected, cli.Any(f => f.RuleId == ruleId));

        var compilation = CSharpCompilation.Create("V42Shapes", [CSharpSyntaxTree.ParseText(source, path: "20261222_V42.cs")]);
        var diagnostics = await compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new EfCoreMigrationDiagnosticAnalyzer()))
            .GetAnalyzerDiagnosticsAsync();
        Assert.DoesNotContain(diagnostics, d => d.Id == "AD0001");
        Assert.Equal(expected, diagnostics.Any(d => d.Id == ruleId));
    }

    [Fact]
    public void McpStdioServer_Exposes30RulesWithLockImpact()
    {
        var server = new McpStdioServer(new MigrationAnalyzer());
        var listJson = server.HandleJsonRpcMessage("""{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"list_safety_rules","arguments":{}}}""")!;
        Assert.Contains("SMG030", listJson);
        Assert.Contains("lockImpact", listJson);

        var explainJson = server.HandleJsonRpcMessage("""{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"explain_rule","arguments":{"ruleId":"SMG023"}}}""")!;
        Assert.Contains("ACCESS EXCLUSIVE", explainJson);
    }
}
