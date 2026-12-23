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
    public void AllRules_HaveLockImpactMetadata_AndIdsWithoutGaps()
    {
        Assert.Equal(Enumerable.Range(1, 28).Select(n => $"SMG{n:000}"), RuleCatalog.All.Select(r => r.Metadata.Id));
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

        var smg006 = Assert.Single(findings, f => f.RuleId == "SMG006");
        Assert.Equal("20261222143000_AddTenantAndShrinkCode", smg006.MigrationId);
        Assert.Contains("from 'nvarchar(200)' to 'nvarchar(50)'", smg006.Message);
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
    public void CrossMigrationTimeline_NamesTheNarrowingInOneFinding()
    {
        var tempDir = Directory.CreateTempSubdirectory("sqlguard-v42-narrow-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "001_create.sql"),
                "CREATE TABLE dbo.Customers (Id INT PRIMARY KEY, Email NVARCHAR(320) NOT NULL);");
            File.WriteAllText(Path.Combine(tempDir, "002_shrink.sql"),
                "ALTER TABLE dbo.Customers ALTER COLUMN Email NVARCHAR(100) NOT NULL;");

            var report = new MigrationAnalyzer().AnalyzePath(tempDir);
            var narrow = Assert.Single(report.Findings, f => f.FilePath.EndsWith("002_shrink.sql", StringComparison.Ordinal) && f.LineNumber == 1);
            Assert.Equal("SMG006", narrow.RuleId);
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
        // SMG022: only a key the database fills with NEWID() is random. EF Core generates sequential values itself.
        { "SMG022", """b.CreateTable(name: "Events", columns: table => new { Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false, defaultValueSql: "(newid())") }, constraints: table => { table.PrimaryKey("PK_Events", x => x.Id); });""", true },
        { "SMG022", """b.AddColumn<Guid>(name: "Id", table: "Events", type: "uniqueidentifier", nullable: false, defaultValueSql: "NEWID()"); b.AddPrimaryKey(name: "PK_Events", table: "Events", column: "Id");""", true },
        { "SMG022", """b.CreateTable(name: "Events", columns: table => new { Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false) }, constraints: table => { table.PrimaryKey("PK_Events", x => x.Id); });""", false },
        { "SMG022", """b.CreateTable(name: "Events", columns: table => new { Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false, defaultValueSql: "NEWSEQUENTIALID()") }, constraints: table => { table.PrimaryKey("PK_Events", x => x.Id); });""", false },
        { "SMG022", """b.CreateTable(name: "Events", columns: table => new { Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false, defaultValueSql: "NEWID()") }, constraints: table => { table.PrimaryKey("PK_Events", x => x.Id).Annotation("SqlServer:Clustered", false); });""", false },

        // SMG025: non-deterministic default vs constant default
        { "SMG025", """b.AddColumn<Guid>(name: "RowGuid", table: "Orders", type: "uniqueidentifier", nullable: false, defaultValueSql: "NEWID()");""", true },
        { "SMG025", """b.AddColumn<DateTime>(name: "CreatedUtc", table: "Orders", type: "datetime2", nullable: false, defaultValueSql: "GETUTCDATE()");""", false },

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

        var diagnostics = await RunIdeAnalyzer(source);
        Assert.DoesNotContain(diagnostics, d => d.Id == "AD0001");
        Assert.Equal(expected, diagnostics.Any(d => d.Id == ruleId));
    }

    [Theory]
    [InlineData("""type: "nvarchar(50)", maxLength: 50, nullable: true, oldClrType: typeof(string), oldType: "nvarchar(200)", oldMaxLength: 200""", "string", "from 200 to 50")]
    [InlineData("""type: "int", nullable: false, oldClrType: typeof(long), oldType: "bigint" """, "int", "from 'bigint' to 'int'")]
    [InlineData("""type: "datetime2", nullable: false, oldClrType: typeof(string), oldType: "nvarchar(50)" """, "DateTime", null)]
    public async Task ColumnChange_IsReportedOnce_AndSaysWhatIsCutOff(string change, string clrType, string? narrowing)
    {
        var source = $"public class M {{ protected void Up(MigrationBuilder b)\n{{\nb.AlterColumn<{clrType}>(name: \"Code\", table: \"Orders\", {change});\n}} }}";
        var cli = Assert.Single(new MigrationAnalyzer().AnalyzeContent("20261222_V42.cs", source, MigrationFileKind.EfCoreMigration));
        var ide = Assert.Single(await RunIdeAnalyzer(source));

        Assert.Equal("SMG006", cli.RuleId);
        Assert.Equal("SMG006", ide.Id);
        Assert.Equal(narrowing is not null, cli.Message.Contains("narrows", StringComparison.Ordinal));
        Assert.Equal(narrowing is not null, ide.GetMessage().Contains("narrows", StringComparison.Ordinal));
        if (narrowing is not null)
        {
            Assert.Contains(narrowing, cli.Message);
            Assert.Contains(narrowing, ide.GetMessage());
        }
    }

    [Fact]
    public async Task CascadeDelete_WhichEfCoreUsesByDefault_IsNotReported()
    {
        const string source = """
            public class M { protected void Up(MigrationBuilder b)
            {
            b.CreateIndex("IX_Lines_OrderId", "OrderLines", "OrderId");
            b.AddForeignKey(name: "FK_Lines_Orders", table: "OrderLines", column: "OrderId", principalTable: "Orders", principalColumn: "Id", onDelete: ReferentialAction.Cascade);
            } }
            """;
        Assert.DoesNotContain(new MigrationAnalyzer().AnalyzeContent("20261222_V42.cs", source, MigrationFileKind.EfCoreMigration), f => f.LineNumber == 4);
        Assert.DoesNotContain(await RunIdeAnalyzer(source), d => d.Location.GetLineSpan().StartLinePosition.Line == 3);
    }

    [Fact]
    public void RandomKeyAdvice_DoesNotRecommendVersion7Guids()
    {
        // SQL Server compares the last six bytes of a uniqueidentifier first, and those are random in version 7.
        var advice = RuleCatalog.FindById("SMG022")!.Metadata.Remediation;
        Assert.StartsWith("Use DEFAULT NEWSEQUENTIALID()", advice);
        Assert.Contains("Guid.CreateVersion7() does not help", advice);
    }

    [Fact]
    public async Task DroppedRoutine_IsOnlyANote()
    {
        const string source = "public class M { protected void Up(MigrationBuilder b)\n{\nb.Sql(\"DROP PROCEDURE dbo.OldReport;\");\n} }";
        Assert.Equal(Severity.Info, Assert.Single(new MigrationAnalyzer().AnalyzeContent("20261222_V42.cs", source, MigrationFileKind.EfCoreMigration)).Severity);
        Assert.Equal(DiagnosticSeverity.Info, Assert.Single(await RunIdeAnalyzer(source)).Severity);
    }

    [Fact]
    public void PostgresSetNotNull_IsReportedOnce_AndNotAtAllAfterTheSafeSteps()
    {
        const string enforce = "ALTER TABLE orders ALTER COLUMN tenant_id SET NOT NULL;";
        const string safeSteps = "ALTER TABLE orders ADD CONSTRAINT ck_nn CHECK (tenant_id IS NOT NULL) NOT VALID;\nALTER TABLE orders VALIDATE CONSTRAINT ck_nn;\n";
        var config = new SqlGuardConfig { Dialect = DatabaseDialect.PostgreSql };

        Assert.Equal("SMG023", Assert.Single(new MigrationAnalyzer().AnalyzeContent("001.sql", enforce, MigrationFileKind.TSqlScript, config)).RuleId);
        Assert.Empty(new MigrationAnalyzer().AnalyzeContent("001.sql", safeSteps + enforce, MigrationFileKind.TSqlScript, config));
    }

    [Theory]
    [InlineData("CHECK ((tenant_id IS NOT NULL) AND (total IS NOT NULL))", 0)]
    [InlineData("CHECK (tenant_id IS NOT NULL OR total IS NOT NULL)", 2)]
    [InlineData("CHECK (NOT (tenant_id IS NOT NULL))", 2)]
    [InlineData("CHECK (total > 0)", 2)]
    public void CheckConstraint_CountsOnlyWhenItProvesTheColumnIsNotNull(string check, int expected)
    {
        var sql = $"ALTER TABLE orders ADD CONSTRAINT ck {check} NOT VALID;\nALTER TABLE orders VALIDATE CONSTRAINT ck;\nALTER TABLE orders ALTER COLUMN tenant_id SET NOT NULL;\nALTER TABLE orders ALTER COLUMN total SET NOT NULL;";
        var findings = new MigrationAnalyzer().AnalyzeContent("001.sql", sql, MigrationFileKind.TSqlScript, new SqlGuardConfig { Dialect = DatabaseDialect.PostgreSql });
        Assert.Equal(expected, findings.Count(f => f.RuleId == "SMG023"));
    }

    [Fact]
    public void SmallerModelLimitOnTheSameColumnType_IsNotCalledNarrowing()
    {
        const string source = "public class M { protected void Up(MigrationBuilder b)\n{\nb.AlterColumn<string>(name: \"Body\", table: \"Orders\", type: \"nvarchar(max)\", maxLength: 5000, nullable: false, oldClrType: typeof(string), oldType: \"nvarchar(max)\", oldMaxLength: 8000, oldNullable: true);\n} }";
        var finding = Assert.Single(new MigrationAnalyzer().AnalyzeContent("20261222_V42.cs", source, MigrationFileKind.EfCoreMigration));
        Assert.Equal("SMG006", finding.RuleId);
        Assert.DoesNotContain("narrows", finding.Message);
    }

    [Fact]
    public void CheckConstraintAddedInAnEarlierMigration_OnlyCoversItsOwnColumn()
    {
        var tempDir = Directory.CreateTempSubdirectory("sqlguard-v42-check-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "001_add.sql"), "ALTER TABLE orders ADD CONSTRAINT ck_nn CHECK (tenant_id IS NOT NULL) NOT VALID;");
            File.WriteAllText(Path.Combine(tempDir, "002_validate.sql"), "ALTER TABLE orders VALIDATE CONSTRAINT ck_nn;");
            File.WriteAllText(Path.Combine(tempDir, "003_enforce.sql"), "ALTER TABLE orders ALTER COLUMN tenant_id SET NOT NULL;\nALTER TABLE orders ALTER COLUMN total SET NOT NULL;");

            var report = new MigrationAnalyzer().AnalyzePath(tempDir, new SqlGuardConfig { Dialect = DatabaseDialect.PostgreSql });
            Assert.Equal(2, Assert.Single(report.Findings, f => f.RuleId == "SMG023").LineNumber);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task<ImmutableArray<Diagnostic>> RunIdeAnalyzer(string source) =>
        await CSharpCompilation.Create("V42Shapes", [CSharpSyntaxTree.ParseText(source, path: "20261222_V42.cs")])
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new EfCoreMigrationDiagnosticAnalyzer()))
            .GetAnalyzerDiagnosticsAsync();

    [Fact]
    public void McpStdioServer_ExposesEveryRuleWithLockImpact()
    {
        var server = new McpStdioServer(new MigrationAnalyzer());
        var listJson = server.HandleJsonRpcMessage("""{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"list_safety_rules","arguments":{}}}""")!;
        Assert.Contains("SMG028", listJson);
        Assert.DoesNotContain("SMG029", listJson);
        Assert.Contains("lockImpact", listJson);

        var explainJson = server.HandleJsonRpcMessage("""{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"explain_rule","arguments":{"ruleId":"SMG023"}}}""")!;
        Assert.Contains("ACCESS EXCLUSIVE", explainJson);
    }
}
