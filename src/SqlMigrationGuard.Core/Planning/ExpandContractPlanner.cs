using System.Text;
using SqlMigrationGuard.Core.Models;

namespace SqlMigrationGuard.Core.Planning;

public sealed record ExpandContractPhase(string Phase, string Goal, string Example);

public sealed record SafeMigrationPlan(
    string RuleId,
    string Title,
    string FilePath,
    int LineNumber,
    string Summary,
    IReadOnlyList<ExpandContractPhase> Phases);

/// <summary>
/// Generates zero-downtime Expand-Backfill-Contract migration plans for detected hazards.
/// </summary>
public static class ExpandContractPlanner
{
    public static IReadOnlyList<SafeMigrationPlan> BuildPlans(AnalysisReport report)
    {
        var plans = new List<SafeMigrationPlan>();
        foreach (var finding in report.Findings)
        {
            plans.Add(BuildPlanForFinding(finding));
        }
        return plans;
    }

    public static SafeMigrationPlan BuildPlanForFinding(MigrationFinding finding) =>
        finding.RuleId.ToUpperInvariant() switch
        {
            "SMG001" => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                "Drop tables in 3 safe releases so running app pods never hit 'Invalid object name'.",
                [
                    new("1. Expand / Decouple", "Remove all reads/writes to the table in application code and deploy.", "// Remove DbSet<LegacyTable> and all queries; deploy app vN+1"),
                    new("2. Verify & Archive", "Confirm zero reads/writes in telemetry and export an archive backup if needed.", "SELECT * FROM sys.dm_db_index_usage_stats WHERE object_id = OBJECT_ID('dbo.LegacyTable');"),
                    new("3. Contract", "Drop the unused table in a follow-up migration with an explicit suppression.", "-- sqlguard-ignore SMG001: table unused since release vN+1\nDROP TABLE dbo.LegacyTable;")
                ]),

            "SMG002" => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                "Remove column references before dropping so blue/green slots do not fail.",
                [
                    new("1. Decouple Code", "Stop selecting/writing the column in EF Core entities and queries; make it nullable if needed.", "// Remove property from entity + ignore in OnModelCreating; deploy app vN+1"),
                    new("2. Wait for Slot Drain", "Ensure all previous app instances/staging slots are drained.", "// Verify zero references in production logs"),
                    new("3. Contract", "Drop the column in a separate follow-up migration.", "-- sqlguard-ignore SMG002: column unreferenced since vN+1\nALTER TABLE dbo.Orders DROP COLUMN LegacyCol;")
                ]),

            "SMG004" => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                "Add NOT NULL columns safely without failing on populated production tables.",
                [
                    new("1. Expand (Nullable)", "Add the column as nullable (or with an explicit constant DEFAULT constraint).", "ALTER TABLE dbo.Orders ADD TenantId UNIQUEIDENTIFIER NULL;"),
                    new("2. Backfill & Dual-Write", "Deploy app writing the column for new rows, then backfill existing rows in batches.", "WHILE 1 = 1 BEGIN UPDATE TOP (5000) dbo.Orders SET TenantId = ... WHERE TenantId IS NULL; IF @@ROWCOUNT = 0 BREAK; END"),
                    new("3. Contract (NOT NULL)", "Validate with WITH NOCHECK / CHECK CONSTRAINT or alter to NOT NULL.", "ALTER TABLE dbo.Orders ALTER COLUMN TenantId UNIQUEIDENTIFIER NOT NULL;")
                ]),

            "SMG005" => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                "Build SQL Server indexes online to avoid blocking concurrent writes.",
                [
                    new("1. Online Index Build", "Add WITH (ONLINE = ON) and SET LOCK_TIMEOUT to prevent write blocking.", "SET LOCK_TIMEOUT 5000;\nCREATE NONCLUSTERED INDEX IX_Orders_CustomerId ON dbo.Orders (CustomerId) WITH (ONLINE = ON);")
                ]),

            "SMG006" => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                "Avoid full-table Sch-M locks and data-truncation failures on column type or length narrowing.",
                [
                    new("1. Pre-Check & Expand", "Verify max data length/precision in prod and add a nullable shadow column.", "SELECT MAX(LEN(Code)) FROM dbo.Orders;\nALTER TABLE dbo.Orders ADD CodeV2 NVARCHAR(50) NULL;"),
                    new("2. Dual-Write & Batched Backfill", "Enforce the narrower limit in application validation and backfill in TOP (5000) batches.", "UPDATE TOP (5000) dbo.Orders SET CodeV2 = LEFT(Code, 50) WHERE CodeV2 IS NULL;"),
                    new("3. Cutover & Contract", "Switch reads to the new column, deploy, then drop the old column in a later release.", "-- Switch reads to CodeV2, then drop Code in release vN+2")
                ]),

            "SMG008" => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                "Replace in-place renames with Expand-Contract so old and new pods coexist.",
                [
                    new("1. Expand", "Add the new column/table alongside the old one.", "ALTER TABLE dbo.Users ADD DisplayName NVARCHAR(200) NULL;"),
                    new("2. Dual-Write & Backfill", "Dual-write both names in app code and backfill existing rows.", "UPDATE TOP (5000) dbo.Users SET DisplayName = FullName WHERE DisplayName IS NULL;"),
                    new("3. Contract", "Read exclusively from the new name, deploy, then drop the old column in a follow-up migration.", "-- sqlguard-ignore SMG002: replaced by DisplayName\nALTER TABLE dbo.Users DROP COLUMN FullName;")
                ]),

            "SMG009" => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                "Build PostgreSQL indexes concurrently outside a transaction block.",
                [
                    new("1. Concurrent Index", "Use CREATE INDEX CONCURRENTLY (with suppressTransaction: true in EF Core).", "CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_orders_customer_id ON orders (customer_id);")
                ]),

            "SMG011" => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                "Decouple constraint creation from full-table validation in SQL Server.",
                [
                    new("1. Add WITH NOCHECK", "Add the constraint without scanning existing rows (brief metadata lock only).", "ALTER TABLE dbo.Orders WITH NOCHECK ADD CONSTRAINT FK_Orders_Customers FOREIGN KEY (CustomerId) REFERENCES dbo.Customers(Id);"),
                    new("2. Validate Separately", "Enable trusted validation in a follow-up step.", "ALTER TABLE dbo.Orders WITH CHECK CHECK CONSTRAINT FK_Orders_Customers;")
                ]),

            "SMG022" => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                "Stop filling SQL Server clustered keys with random NEWID() values.",
                [
                    new("1. Sequential GUID or Nonclustered PK", "Use DEFAULT NEWSEQUENTIALID(), or mark the GUID PK NONCLUSTERED. Guid.CreateVersion7() values are still random in SQL Server's sort order.", "CREATE TABLE dbo.Orders (\n    Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWSEQUENTIALID(),\n    CONSTRAINT PK_Orders PRIMARY KEY CLUSTERED (Id)\n);")
                ]),

            "SMG023" => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                "Enforce PostgreSQL NOT NULL without an ACCESS EXCLUSIVE full-table scan.",
                [
                    new("1. Add NOT VALID Check Constraint", "Register the NOT NULL check for new/updated rows with a brief metadata lock.", "ALTER TABLE orders ADD CONSTRAINT ck_orders_tenant_nn CHECK (tenant_id IS NOT NULL) NOT VALID;"),
                    new("2. Validate Concurrently", "Scan existing rows under SHARE UPDATE EXCLUSIVE (does not block reads or writes).", "ALTER TABLE orders VALIDATE CONSTRAINT ck_orders_tenant_nn;"),
                    new("3. Promote to NOT NULL & Cleanup", "PostgreSQL skips the full-table scan because the validated CHECK constraint proves non-nullability.", "ALTER TABLE orders ALTER COLUMN tenant_id SET NOT NULL;\nALTER TABLE orders DROP CONSTRAINT ck_orders_tenant_nn;")
                ]),

            "SMG024" => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                "Restore trusted constraint enforcement and active triggers before finishing the migration.",
                [
                    new("1. Re-Enable with WITH CHECK", "Use WITH CHECK CHECK CONSTRAINT so SQL Server marks is_not_trusted = 0 for the query optimizer.", "ALTER TABLE dbo.Orders WITH CHECK CHECK CONSTRAINT ALL;\nENABLE TRIGGER ALL ON dbo.Orders;")
                ]),

            "SMG025" => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                "Avoid full-table page rewrites when adding non-deterministic defaults like NEWID().",
                [
                    new("1. Add Nullable + Default", "Add the column as NULL with DEFAULT NEWID() (instant metadata-only operation for future inserts).", "ALTER TABLE dbo.Orders ADD PublicId UNIQUEIDENTIFIER NULL CONSTRAINT DF_Orders_PublicId DEFAULT NEWID();"),
                    new("2. Batched Backfill", "Populate historical rows in small TOP (5000) chunks without lock escalation.", "WHILE 1 = 1 BEGIN UPDATE TOP (5000) dbo.Orders SET PublicId = NEWID() WHERE PublicId IS NULL; IF @@ROWCOUNT = 0 BREAK; END"),
                    new("3. Contract (NOT NULL)", "Enforce NOT NULL once zero NULL rows remain.", "ALTER TABLE dbo.Orders ALTER COLUMN PublicId UNIQUEIDENTIFIER NOT NULL;")
                ]),

            "SMG026" => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                "Update or retire views, procedures, and functions without breaking live application pods.",
                [
                    new("1. Update In-Place or Decouple Callers", "Use CREATE OR ALTER / CREATE OR REPLACE for modifications, or remove app callers one release before dropping.", "CREATE OR ALTER VIEW dbo.v_ActiveOrders AS\nSELECT Id, CustomerId, Status FROM dbo.Orders WHERE IsActive = 1;")
                ]),

            "SMG027" => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                "Rebuild or defragment SQL Server indexes without blocking production reads and writes.",
                [
                    new("1. Online Rebuild or Reorganize", "Use WITH (ONLINE = ON) on Azure SQL / Enterprise, or ALTER INDEX ... REORGANIZE on Standard Edition.", "SET LOCK_TIMEOUT 5000;\nALTER INDEX IX_Orders_CustomerId ON dbo.Orders REBUILD WITH (ONLINE = ON);")
                ]),

            "SMG021" => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                "Refresh PostgreSQL materialized views and rebuild indexes without blocking SELECT traffic.",
                [
                    new("1. Concurrent Refresh / Reindex", "Add CONCURRENTLY (ensure materialized views have a UNIQUE index first).", "REFRESH MATERIALIZED VIEW CONCURRENTLY mv_daily_revenue;\nREINDEX INDEX CONCURRENTLY ix_orders_customer_id;")
                ]),

            _ => new(finding.RuleId, finding.Title, finding.FilePath, finding.LineNumber,
                finding.Message,
                [
                    new("1. Remediate", finding.Remediation, finding.CodeSnippet)
                ])
        };

    public static string FormatPlansMarkdown(IReadOnlyList<SafeMigrationPlan> plans)
    {
        if (plans.Count == 0)
            return "## SqlMigrationGuard Expand-Contract Plan\n\nNo hazards detected, the migration is safe to deploy as-is.\n";

        var sb = new StringBuilder();
        sb.AppendLine("## SqlMigrationGuard Expand-Contract Plan");
        sb.AppendLine();
        sb.AppendLine($"Generated **{plans.Count}** zero-downtime remediation plan(s):");
        sb.AppendLine();

        foreach (var plan in plans)
        {
            var file = Path.GetFileName(plan.FilePath);
            sb.AppendLine($"### `{plan.RuleId}`: {plan.Title} (`{file}:{plan.LineNumber}`)");
            sb.AppendLine(plan.Summary);
            sb.AppendLine();
            foreach (var phase in plan.Phases)
            {
                sb.AppendLine($"- **{phase.Phase}:** {phase.Goal}");
                if (!string.IsNullOrWhiteSpace(phase.Example))
                {
                    sb.AppendLine("  ```sql");
                    foreach (var line in phase.Example.Split('\n'))
                        sb.AppendLine($"  {line}");
                    sb.AppendLine("  ```");
                }
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }
}
