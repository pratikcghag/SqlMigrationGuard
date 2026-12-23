using SqlMigrationGuard.Cli.Formatters;
using SqlMigrationGuard.Core.Analyzers;
using SqlMigrationGuard.Core.Models;
using Xunit;

namespace SqlMigrationGuard.Tests;

public sealed class V30TimelineAndHtmlTests
{
    private readonly MigrationAnalyzer _analyzer = new();

    [Fact]
    public void CrossMigrationTimeline_SuppressesFkWarningWhenIndexedInEarlierFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sqlguard-v3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "001_create_orders.sql"), """
                CREATE TABLE dbo.Orders (Id INT PRIMARY KEY, CustomerId INT NOT NULL);
                CREATE NONCLUSTERED INDEX IX_Orders_CustomerId ON dbo.Orders (CustomerId) WITH (ONLINE = ON);
                """);

            File.WriteAllText(Path.Combine(tempDir, "002_add_fk.sql"), """
                ALTER TABLE dbo.Orders WITH NOCHECK ADD CONSTRAINT FK_Orders_Customers FOREIGN KEY (CustomerId) REFERENCES dbo.Customers(Id);
                """);

            var report = _analyzer.AnalyzePath(tempDir);
            Assert.DoesNotContain(report.Findings, f => f.RuleId == "SMG007");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CrossMigrationTimeline_DetectsDuplicateIndexAcrossMigrations_SMG019()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sqlguard-v3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "001_idx.sql"),
                "CREATE NONCLUSTERED INDEX IX_Orders_CustomerId ON dbo.Orders (CustomerId) WITH (ONLINE = ON);");
            File.WriteAllText(Path.Combine(tempDir, "002_dup_idx.sql"),
                "CREATE NONCLUSTERED INDEX IX_Orders_CustomerId_V2 ON dbo.Orders (CustomerId) WITH (ONLINE = ON);");

            var report = _analyzer.AnalyzePath(tempDir);
            var dup = Assert.Single(report.Findings, f => f.RuleId == "SMG019");
            Assert.Contains("001_idx.sql", dup.Message);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Rule_SMG020_FlagsCreateTableWithoutPrimaryKeyInSqlAndEfCore()
    {
        const string sqlHeap = "CREATE TABLE dbo.HeapEvents (Payload NVARCHAR(200) NULL);";
        const string sqlWithPk = "CREATE TABLE dbo.SafeEvents (Id INT PRIMARY KEY, Payload NVARCHAR(200) NULL);";
        const string efHeap = """
            using Microsoft.EntityFrameworkCore.Migrations;
            public partial class HeapMig : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.CreateTable(name: "HeapEvents", columns: table => new { });
                }
            }
            """;

        Assert.Contains(_analyzer.AnalyzeContent("h.sql", sqlHeap, MigrationFileKind.TSqlScript), f => f.RuleId == "SMG020");
        Assert.DoesNotContain(_analyzer.AnalyzeContent("s.sql", sqlWithPk, MigrationFileKind.TSqlScript), f => f.RuleId == "SMG020");
        Assert.Contains(_analyzer.AnalyzeContent("HeapMig.cs", efHeap, MigrationFileKind.EfCoreMigration), f => f.RuleId == "SMG020");
    }

    [Fact]
    public void ReportFormatter_HtmlAndSarifHelpUri_WorkCorrectly()
    {
        const string sql = "ALTER TABLE dbo.Orders ADD TenantId UNIQUEIDENTIFIER NOT NULL;";
        var findings = _analyzer.AnalyzeContent("001_tenant.sql", sql, MigrationFileKind.TSqlScript);
        var report = new AnalysisReport(["001_tenant.sql"], findings);

        var html = ReportFormatter.Format(report, "html");
        Assert.Contains("<!DOCTYPE html>", html);
        Assert.Contains("SqlMigrationGuard v4.2.0 Report", html);
        Assert.Contains("Zero-Downtime Expand-Contract Plan", html);
        Assert.Contains("SMG004", html);

        var sarif = ReportFormatter.Format(report, "sarif");
        Assert.Contains("https://pratikcghag.github.io/SqlMigrationGuard/#SMG004", sarif);
        Assert.Contains("\"version\": \"4.2.0\"", sarif);
    }
}
