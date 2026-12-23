using SqlMigrationGuard.Core.Configuration;
using SqlMigrationGuard.Core.Models;
using SqlMigrationGuard.Core.Parsing;

namespace SqlMigrationGuard.Core.Rules;

public interface IMigrationRule
{
    RuleMetadata Metadata { get; }
    DatabaseDialect SupportedDialect => DatabaseDialect.All;
    IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind);
    IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed) =>
        Evaluate(filePath, content, kind);
}

public static class RuleCatalog
{
    public static IReadOnlyList<IMigrationRule> All { get; } =
    [
        new DestructiveDropTableRule(),
        new DestructiveDropColumnRule(),
        new TruncateTableRule(),
        new NonNullableColumnWithoutDefaultRule(),
        new OfflineIndexCreationRule(),
        new AlterColumnLockHazardRule(),
        new ForeignKeyWithoutIndexRule(),
        new RenameBreakingZeroDowntimeRule(),
        new PostgresIndexWithoutConcurrentlyRule(),
        new UnboundedUpdateOrDeleteRule(),
        new AddConstraintWithoutNoCheckRule(),
        new DynamicSqlExecutionRule(),
        new MissingXactAbortRule(),
        new MissingLockTimeoutRule(),
        new DropIndexLockHazardRule(),
        new UnbatchedDataMigrationRule(),
        new UnboundedMaxVarcharRule(),
        new SelectStarInSchemaObjectRule(),
        new DuplicateIndexRule(),
        new MissingPrimaryKeyRule(),
        new NarrowColumnDataLossRule(),
        new ClusteredGuidPrimaryKeyRule(),
        new PostgresSetNotNullWithoutCheckRule(),
        new DisabledConstraintOrTriggerRule(),
        new VolatileDefaultTableRewriteRule(),
        new DestructiveDropRoutineOrViewRule(),
        new OfflineIndexRebuildRule(),
        new PostgresTableRewriteMaintenanceRule(),
        new ForeignKeyCascadeDeleteRule(),
        new PostgresNonConcurrentRefreshOrReindexRule()
    ];

    public static IMigrationRule? FindById(string ruleId) =>
        All.FirstOrDefault(r => r.Metadata.Id.Equals(ruleId, StringComparison.OrdinalIgnoreCase));

    internal static ParsedMigration ParseForKind(string content, MigrationFileKind kind) =>
        kind == MigrationFileKind.EfCoreMigration
            ? RoslynEfCoreAnalyzer.Parse(content)
            : TSqlAstAnalyzer.Parse(content);

    internal static string GetLineSnippet(string content, int lineNumber)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        return lineNumber >= 1 && lineNumber <= lines.Length
            ? lines[lineNumber - 1].Trim()
            : string.Empty;
    }

    internal static bool IsSuppressed(string content, int lineNumber, string ruleId)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');

        // File-level suppression in first 3 lines: -- sqlguard-ignore-file SMG001 or // sqlguard-ignore-file all
        for (var i = 0; i < Math.Min(3, lines.Length); i++)
        {
            var header = lines[i];
            if (header.Contains("sqlguard-ignore-file", StringComparison.OrdinalIgnoreCase)
                && (header.Contains(ruleId, StringComparison.OrdinalIgnoreCase) || header.Contains("all", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        // Inline or previous-line suppression: -- sqlguard-ignore SMG004: reason
        for (var offset = -1; offset <= 0; offset++)
        {
            var idx = lineNumber - 1 + offset;
            if (idx < 0 || idx >= lines.Length) continue;
            var line = lines[idx];
            if (line.Contains("sqlguard-ignore", StringComparison.OrdinalIgnoreCase)
                && (line.Contains(ruleId, StringComparison.OrdinalIgnoreCase) || line.Contains("all", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    internal static MigrationFinding? CreateFindingIfNotSuppressed(
        RuleMetadata meta,
        string filePath,
        string content,
        int line,
        string message,
        string? targetTable = null,
        ParsedMigration? parsed = null)
    {
        if (IsSuppressed(content, line, meta.Id))
            return null;

        var migrationId = parsed?.ResolveMigrationId(line);

        return new MigrationFinding(
            meta.Id,
            meta.DefaultSeverity,
            filePath,
            line,
            meta.Title,
            message,
            meta.Remediation,
            GetLineSnippet(content, line),
            targetTable,
            meta.LockImpact,
            migrationId);
    }
}

internal abstract class AstMigrationRule : IMigrationRule
{
    public abstract RuleMetadata Metadata { get; }
    public virtual DatabaseDialect SupportedDialect => DatabaseDialect.All;

    public IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind) =>
        Evaluate(filePath, content, kind, RuleCatalog.ParseForKind(content, kind));

    public abstract IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed);
}

internal sealed class DestructiveDropTableRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG001",
        Severity.Error,
        "Destructive DROP TABLE detected",
        "Dropping a table in a forward migration causes irreversible data loss and breaks running application instances during rolling deployments.",
        "Use expand-and-contract: stop reading/writing the table in code first, archive/backup data, then drop in a separate follow-up release (or annotate with // sqlguard-ignore: SMG001).",
        "Sch-M / ACCESS EXCLUSIVE (irreversible data loss)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.DropTables)
        {
            var detail = string.IsNullOrEmpty(op.TableName)
                ? "Forward migration drops a database table."
                : op.FromEmbeddedSql
                    ? $"Embedded migrationBuilder.Sql() drops table '{op.TableName}'."
                    : $"Forward migration drops table '{op.TableName}'.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class DestructiveDropColumnRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG002",
        Severity.Error,
        "Destructive DROP COLUMN detected",
        "Dropping a column breaks older app instances still querying that column during zero-downtime / staging-slot swaps.",
        "Remove all application references and deploy first, then drop the column in a subsequent migration.",
        "Sch-M / ACCESS EXCLUSIVE (breaks active app pods)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.DropColumns)
        {
            var detail = string.IsNullOrEmpty(op.ColumnName)
                ? "Forward migration drops a column that running instances may still select."
                : $"Forward migration drops column '{op.ColumnName}' that running instances may still select.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class TruncateTableRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG003",
        Severity.Error,
        "TRUNCATE TABLE detected in migration",
        "TRUNCATE TABLE acquires a schema-modification (Sch-M) lock and irreversibly wipes table data without row-level logging.",
        "Avoid TRUNCATE TABLE in automated migrations; use batched DELETE or an explicit operational runbook.",
        "Sch-M / ACCESS EXCLUSIVE (blocks all reads + writes)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.TruncateTables)
        {
            var detail = string.IsNullOrEmpty(op.TableName)
                ? "Migration contains a TRUNCATE TABLE statement."
                : $"Migration truncates table '{op.TableName}'.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class NonNullableColumnWithoutDefaultRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG004",
        Severity.Error,
        "Non-nullable column added without default value",
        "Adding a NOT NULL column without a default fails immediately on populated tables in SQL Server and PostgreSQL.",
        "Add the column as nullable first, backfill existing rows in batches, then add a DEFAULT constraint or alter to NOT NULL.",
        "Sch-M / ACCESS EXCLUSIVE (fails on populated tables)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.AddColumns)
        {
            if (!op.IsNotNull || op.HasDefaultOrIdentity)
                continue;

            // Stateful schema context: if the table was just created in this same migration, it is empty.
            if (parsed.WasTableCreatedEarlier(op.TableName, op.LineNumber))
                continue;

            var detail = kind == MigrationFileKind.EfCoreMigration && !op.FromEmbeddedSql
                ? $"EF Core AddColumn '{op.ColumnName}' on '{op.TableName}' specifies nullable: false without defaultValue or defaultValueSql."
                : $"SQL ALTER TABLE '{op.TableName}' ADD '{op.ColumnName}' defines a NOT NULL column without a DEFAULT constraint.";

            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class OfflineIndexCreationRule : AstMigrationRule
{
    public override DatabaseDialect SupportedDialect => DatabaseDialect.SqlServer;

    public override RuleMetadata Metadata { get; } = new(
        "SMG005",
        Severity.Warning,
        "SQL Server CREATE INDEX without ONLINE = ON",
        "Creating an index offline in SQL Server blocks concurrent writes on large tables for the duration of the build.",
        "Add WITH (ONLINE = ON) on Azure SQL / SQL Server Enterprise, or schedule during a maintenance window.",
        "Shared (S) / Sch-M Lock (blocks concurrent writes)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.CreateIndexes)
        {
            if (kind == MigrationFileKind.EfCoreMigration && !op.FromEmbeddedSql)
                continue;

            if (op.HasOnlineOn || op.HasConcurrently || op.IsPostgreSqlSyntax)
                continue;

            if (parsed.WasTableCreatedEarlier(op.TableName, op.LineNumber))
                continue;

            var finding = RuleCatalog.CreateFindingIfNotSuppressed(
                Metadata, filePath, content, op.LineNumber,
                "CREATE INDEX statement omits WITH (ONLINE = ON), which can block table writes in SQL Server.",
                op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class AlterColumnLockHazardRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG006",
        Severity.Warning,
        "ALTER COLUMN lock / table-rebuild hazard",
        "Changing a column's data type, length, or nullability can trigger a full table scan or Sch-M / ACCESS EXCLUSIVE lock.",
        "Verify whether the change is metadata-only; for type changes on large tables, use an expand-and-contract shadow column.",
        "Sch-M / ACCESS EXCLUSIVE (blocks reads + writes)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.AlterColumns)
        {
            if (parsed.WasTableCreatedEarlier(op.TableName, op.LineNumber))
                continue;

            var detail = string.IsNullOrEmpty(op.ColumnName)
                ? "Migration alters an existing column definition (verify lock duration on production row counts)."
                : $"Migration alters existing column '{op.ColumnName}' (verify lock duration on production row counts).";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class ForeignKeyWithoutIndexRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG007",
        Severity.Warning,
        "Foreign key added without a matching index",
        "SQL Server and PostgreSQL do not automatically index foreign key columns; missing FK indexes cause full table scans on joins and parent deletes.",
        "Add a corresponding CreateIndex(...) / CREATE INDEX on the foreign key column(s) in the same migration.",
        "Full Table Scan Lock Escalation on Parent Delete/Update");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.AddForeignKeys)
        {
            var allIndexed = op.Columns.Count > 0 && op.Columns.All(c => parsed.IsColumnIndexed(op.TableName, c));
            if (allIndexed)
                continue;

            var colLabel = op.Columns.Count > 0 ? string.Join(", ", op.Columns) : null;
            var detail = colLabel is null
                ? "Foreign key constraint has no matching index in this migration."
                : $"Foreign key on column '{colLabel}' has no matching index in this migration.";

            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class RenameBreakingZeroDowntimeRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG008",
        Severity.Warning,
        "In-place rename breaks zero-downtime deployments",
        "Renaming a table or column breaks active application instances expecting the previous identifier during rolling updates.",
        "Add the new column/table, dual-write or view-alias during transition, deploy app changes, then drop the old name later.",
        "Sch-M & Rolling-Deploy Runtime Error");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.Renames)
        {
            var detail = string.IsNullOrEmpty(op.Target)
                ? $"In-place rename ({op.Kind}) detected; verify zero-downtime compatibility."
                : $"In-place {op.Kind} on '{op.Target}' detected; verify zero-downtime compatibility.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.Target, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class PostgresIndexWithoutConcurrentlyRule : AstMigrationRule
{
    public override DatabaseDialect SupportedDialect => DatabaseDialect.PostgreSql;

    public override RuleMetadata Metadata { get; } = new(
        "SMG009",
        Severity.Warning,
        "PostgreSQL CREATE INDEX without CONCURRENTLY",
        "Standard CREATE INDEX in PostgreSQL acquires a SHARE lock that blocks all INSERT/UPDATE/DELETE operations until index creation completes.",
        "Use CREATE INDEX CONCURRENTLY (outside a transaction block) on populated PostgreSQL tables.",
        "SHARE Lock (blocks INSERT / UPDATE / DELETE)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.CreateIndexes)
        {
            if (kind == MigrationFileKind.EfCoreMigration && !op.FromEmbeddedSql)
                continue;

            if (op.HasConcurrently || op.HasOnlineOn || op.IsTSqlSyntax)
                continue;

            if (parsed.WasTableCreatedEarlier(op.TableName, op.LineNumber))
                continue;

            var finding = RuleCatalog.CreateFindingIfNotSuppressed(
                Metadata, filePath, content, op.LineNumber,
                "CREATE INDEX statement omits CONCURRENTLY, blocking concurrent writes on PostgreSQL tables.",
                op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class UnboundedUpdateOrDeleteRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG010",
        Severity.Error,
        "Unbounded UPDATE / DELETE without WHERE clause",
        "An UPDATE or DELETE statement without a WHERE clause mutates or wipes every row in the table and can exhaust the transaction log.",
        "Add an explicit WHERE filter or batch updates in chunks (e.g. TOP (10000)) with explicit targeting.",
        "Exclusive (X) Table Lock Escalation & Log Exhaustion");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.Mutations)
        {
            if (op.HasWhereClause)
                continue;

            var detail = string.IsNullOrEmpty(op.TableName)
                ? $"Migration contains an unbounded {op.Verb} statement with no WHERE clause."
                : $"Migration contains an unbounded {op.Verb} on '{op.TableName}' with no WHERE clause.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class AddConstraintWithoutNoCheckRule : AstMigrationRule
{
    public override DatabaseDialect SupportedDialect => DatabaseDialect.SqlServer;

    public override RuleMetadata Metadata { get; } = new(
        "SMG011",
        Severity.Warning,
        "ADD CONSTRAINT without WITH NOCHECK",
        "Adding a CHECK or FOREIGN KEY constraint with validation scans the entire table under a schema-modification (Sch-M) lock in SQL Server.",
        "Use ALTER TABLE ... WITH NOCHECK ADD CONSTRAINT ..., then run ALTER TABLE ... WITH CHECK CHECK CONSTRAINT ... separately.",
        "Sch-M Lock (blocks reads + writes during validation)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.AddConstraints)
        {
            if (op.IsWithNoCheck || op.IsPrimaryKeyOrDefault)
                continue;

            if (parsed.WasTableCreatedEarlier(op.TableName, op.LineNumber))
                continue;

            var finding = RuleCatalog.CreateFindingIfNotSuppressed(
                Metadata, filePath, content, op.LineNumber,
                "ALTER TABLE ADD CONSTRAINT validates existing rows under a Sch-M lock (missing WITH NOCHECK).",
                op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class DynamicSqlExecutionRule : AstMigrationRule
{
    public override DatabaseDialect SupportedDialect => DatabaseDialect.SqlServer;

    public override RuleMetadata Metadata { get; } = new(
        "SMG012",
        Severity.Warning,
        "Dynamic SQL execution inside migration",
        "Dynamic SQL (sp_executesql / EXEC(...)) hides schema mutations from static analysis and code review.",
        "Prefer explicit, static DDL statements in migrations so reviewers and automated gates can verify safety.",
        "Unbounded / Opaque Runtime Lock Surface");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.DynamicSqlCalls)
        {
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(
                Metadata, filePath, content, op.LineNumber,
                $"Dynamic SQL execution ({op.Form}) detected inside migration script.",
                parsed: parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class MissingXactAbortRule : AstMigrationRule
{
    public override DatabaseDialect SupportedDialect => DatabaseDialect.SqlServer;

    public override RuleMetadata Metadata { get; } = new(
        "SMG013",
        Severity.Info,
        "Multi-statement T-SQL script missing SET XACT_ABORT ON",
        "Without SET XACT_ABORT ON in SQL Server, a runtime error mid-batch can leave a transaction open or partially applied.",
        "Add SET XACT_ABORT ON; at the top of multi-statement transactional T-SQL migration scripts.",
        "Orphaned Open Transaction Lock Leak");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        if (kind != MigrationFileKind.TSqlScript)
            yield break;

        if (parsed.HasXactAbortOn || !parsed.HasBeginTransaction || parsed.DdlStatementCount < 2)
            yield break;

        var finding = RuleCatalog.CreateFindingIfNotSuppressed(
            Metadata, filePath, content, 1,
            "Multi-statement transactional T-SQL script does not enable SET XACT_ABORT ON.",
            parsed: parsed);
        if (finding is not null) yield return finding;
    }
}

internal sealed class MissingLockTimeoutRule : AstMigrationRule
{
    public override DatabaseDialect SupportedDialect => DatabaseDialect.SqlServer;

    public override RuleMetadata Metadata { get; } = new(
        "SMG014",
        Severity.Info,
        "DDL script missing SET LOCK_TIMEOUT guard",
        "Running ALTER/DROP/CREATE INDEX without SET LOCK_TIMEOUT can queue indefinitely behind long-running queries and trigger a cascading blocking chain.",
        "Add SET LOCK_TIMEOUT 5000; (e.g., 5 seconds) before DDL so blocked migrations fail fast and retry safely.",
        "Sch-M Wait Queue convoy (blocks all queued SELECTs)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        if (kind != MigrationFileKind.TSqlScript)
            yield break;

        if (parsed.HasLockTimeout || !parsed.HasBeginTransaction)
            yield break;

        var hasExistingTableDdl = parsed.AlterColumns.Count > 0
            || parsed.DropTables.Count > 0
            || parsed.DropColumns.Count > 0
            || parsed.AddConstraints.Count > 0;

        if (!hasExistingTableDdl)
            yield break;

        var line = parsed.FirstDdlLineNumber > 0 ? parsed.FirstDdlLineNumber : 1;
        var finding = RuleCatalog.CreateFindingIfNotSuppressed(
            Metadata, filePath, content, line,
            "Schema-modifying DDL script does not set SET LOCK_TIMEOUT to prevent blocking chains.",
            parsed: parsed);
        if (finding is not null) yield return finding;
    }
}

internal sealed class DropIndexLockHazardRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG015",
        Severity.Warning,
        "DROP INDEX detected in migration",
        "Dropping an index offline can acquire table locks and immediately regress production query plans that still depend on it.",
        "Verify index usage stats (sys.dm_db_index_usage_stats / pg_stat_user_indexes) and drop with ONLINE = ON or CONCURRENTLY.",
        "Sch-M / ACCESS EXCLUSIVE (blocks reads + writes)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.DropIndexes)
        {
            if (op.IsOnlineOrConcurrent)
                continue;

            var detail = string.IsNullOrEmpty(op.IndexName)
                ? "Migration drops an index without ONLINE = ON / CONCURRENTLY."
                : $"Migration drops index '{op.IndexName}' without ONLINE = ON / CONCURRENTLY.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class UnbatchedDataMigrationRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG016",
        Severity.Warning,
        "Unbatched UPDATE / DELETE backfill in migration",
        "A single large UPDATE or DELETE with a WHERE clause inside a migration can cause lock escalation and transaction log exhaustion on big tables.",
        "Batch data backfills in a loop (e.g., UPDATE TOP (5000) ... WHERE ... while @@ROWCOUNT > 0) or run an out-of-band backfill job.",
        "Row/Page -> Exclusive (X) Table Lock Escalation (>5,000 locks)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.Mutations)
        {
            if (!op.HasWhereClause || op.HasBatchLimit)
                continue;

            var detail = string.IsNullOrEmpty(op.TableName)
                ? $"Filtered {op.Verb} inside migration has no TOP/batch limit; verify row count to avoid lock escalation."
                : $"Filtered {op.Verb} on '{op.TableName}' has no TOP/batch limit; verify row count to avoid lock escalation.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class UnboundedMaxVarcharRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG017",
        Severity.Info,
        "Unbounded NVARCHAR(MAX) / VARCHAR(MAX) column added",
        "Unbounded MAX string columns inflate SQL Server memory grants, cannot be indexed as key columns, and often indicate a missing MaxLength constraint.",
        "Specify an explicit bounded length (e.g., NVARCHAR(256) or [MaxLength(256)]) unless the column genuinely stores large payloads.",
        "LOB Off-Row Allocation & Memory Grant Inflation");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.AddColumns)
        {
            if (!op.IsUnboundedMax)
                continue;

            var detail = string.IsNullOrEmpty(op.ColumnName)
                ? "Migration adds an unbounded NVARCHAR(MAX)/VARCHAR(MAX) column."
                : $"Column '{op.ColumnName}' uses unbounded NVARCHAR(MAX)/VARCHAR(MAX).";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class SelectStarInSchemaObjectRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG018",
        Severity.Warning,
        "SELECT * used in schema object or INSERT",
        "Using SELECT * inside CREATE VIEW or INSERT ... SELECT couples the migration to physical column order and breaks silently when columns change.",
        "List column names explicitly in CREATE VIEW and INSERT ... SELECT statements.",
        "Schema-Drift View Binding & Column-Order Corruption");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.SelectStars)
        {
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(
                Metadata, filePath, content, op.LineNumber,
                $"SELECT * detected inside {op.Context}; specify explicit column names.",
                parsed: parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class DuplicateIndexRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG019",
        Severity.Warning,
        "Duplicate / redundant index on same table and columns",
        "Creating an index on the exact same table and column list already indexed earlier wastes storage and slows down every INSERT/UPDATE/DELETE.",
        "Reuse the existing index or consolidate covering INCLUDE columns instead of creating a duplicate index.",
        "Permanent Write-Amplification & Page-Lock Contention");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        var seenInCurrentFile = new Dictionary<string, CreateIndexOp>(StringComparer.OrdinalIgnoreCase);

        foreach (var op in parsed.CreateIndexes)
        {
            var sig = SchemaTimeline.BuildIndexSignature(op.TableName, op.Columns);
            if (string.IsNullOrEmpty(sig) || op.ReplacesExisting) continue;

            // An index that takes over the name of the old one, or arrives as the old one is dropped, replaces it.
            // A table created here cannot have indexes from earlier migrations.
            var replacesPrior = parsed.WasTableCreatedEarlier(op.TableName, op.LineNumber)
                || IsPriorIndex(op.TableName, op.IndexName)
                || parsed.DropIndexes.Any(d => IsPriorIndex(d.TableName, d.IndexName));
            bool IsPriorIndex(string? table, string? index) =>
                string.Equals(parsed.PriorTimeline?.FindIndexSignature(table, index), sig, StringComparison.OrdinalIgnoreCase);
            var priorSource = replacesPrior ? null : parsed.PriorTimeline?.FindDuplicateIndexSource(op.TableName, op.Columns);
            if (priorSource is not null)
            {
                var finding = RuleCatalog.CreateFindingIfNotSuppressed(
                    Metadata, filePath, content, op.LineNumber,
                    $"Index on {sig} duplicates an index already defined in {priorSource}.",
                    op.TableName, parsed);
                if (finding is not null) yield return finding;
                continue;
            }

            if (seenInCurrentFile.TryGetValue(sig, out var first)
                && !parsed.DropIndexes.Any(d => d.LineNumber >= first.LineNumber && d.LineNumber <= op.LineNumber
                    && string.Equals(ParsedMigration.NormalizeIdentifier(d.IndexName), ParsedMigration.NormalizeIdentifier(first.IndexName), StringComparison.OrdinalIgnoreCase)))
            {
                var finding = RuleCatalog.CreateFindingIfNotSuppressed(
                    Metadata, filePath, content, op.LineNumber,
                    $"Index on {sig} duplicates an index already defined earlier in this migration (line {first.LineNumber}).",
                    op.TableName, parsed);
                if (finding is not null) yield return finding;
                continue;
            }

            seenInCurrentFile[sig] = op;
        }
    }
}

internal sealed class MissingPrimaryKeyRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG020",
        Severity.Warning,
        "CREATE TABLE missing PRIMARY KEY",
        "Tables without a PRIMARY KEY become SQL Server heaps (causing forwarded-record fragmentation) and break logical replication / CDC in PostgreSQL and Azure SQL.",
        "Define an explicit PRIMARY KEY constraint on every table created in migrations.",
        "Heap Forwarded-Record Contention & Replication Block");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.CreateTables)
        {
            if (op.HasPrimaryKey)
                continue;

            // Check if a PRIMARY KEY constraint was added later in the same migration on this table.
            var hasLaterPk = parsed.AddConstraints.Any(c =>
                c.IsPrimaryKeyOrDefault
                && string.Equals(ParsedMigration.NormalizeIdentifier(c.TableName), ParsedMigration.NormalizeIdentifier(op.TableName), StringComparison.OrdinalIgnoreCase));
            if (hasLaterPk)
                continue;

            var detail = string.IsNullOrEmpty(op.TableName)
                ? "CREATE TABLE defines no PRIMARY KEY constraint."
                : $"Table '{op.TableName}' is created without a PRIMARY KEY constraint.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class NarrowColumnDataLossRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG021",
        Severity.Warning,
        "Column length narrowing or precision reduction",
        "Shrinking a column's maximum length, numeric precision/scale, or integer width forces a full-table validation scan under an exclusive lock and aborts deployment if any row exceeds the smaller size.",
        "Pre-check MAX(LEN(col)) in telemetry or expand-and-contract with a new validated column before dropping the wider column.",
        "Sch-M / ACCESS EXCLUSIVE (full table scan + truncation failure)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        var runningTypes = new Dictionary<string, ColumnTypeSpec>(parsed.DeclaredColumnTypes, StringComparer.OrdinalIgnoreCase);

        foreach (var op in parsed.AlterColumns)
        {
            var colKey = ParsedMigration.BuildColumnKey(op.TableName, op.ColumnName);

            if (parsed.WasTableCreatedEarlier(op.TableName, op.LineNumber))
            {
                if (!string.IsNullOrEmpty(colKey) && op.NewTypeSpec is not null)
                    runningTypes[colKey] = op.NewTypeSpec;
                continue;
            }

            if (!string.IsNullOrEmpty(op.ExplicitNarrowingDetail))
            {
                var finding = RuleCatalog.CreateFindingIfNotSuppressed(
                    Metadata, filePath, content, op.LineNumber, op.ExplicitNarrowingDetail, op.TableName, parsed);
                if (finding is not null) yield return finding;
                if (!string.IsNullOrEmpty(colKey) && op.NewTypeSpec is not null)
                    runningTypes[colKey] = op.NewTypeSpec;
                continue;
            }

            if (op.NewTypeSpec is not null)
            {
                ColumnTypeSpec? prior = null;
                if (!string.IsNullOrEmpty(colKey))
                    runningTypes.TryGetValue(colKey, out prior);
                prior ??= parsed.PriorTimeline?.FindColumnType(op.TableName, op.ColumnName);

                if (prior is not null && op.NewTypeSpec.IsNarrowingFrom(prior))
                {
                    var detail = $"ALTER COLUMN narrows '{op.ColumnName}' on '{op.TableName}' from '{prior.DisplayName}' to '{op.NewTypeSpec.DisplayName}', risking silent truncation or deployment failure.";
                    var finding = RuleCatalog.CreateFindingIfNotSuppressed(
                        Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
                    if (finding is not null) yield return finding;
                }

                if (!string.IsNullOrEmpty(colKey))
                    runningTypes[colKey] = op.NewTypeSpec;
            }
        }
    }
}

internal sealed class ClusteredGuidPrimaryKeyRule : AstMigrationRule
{
    public override DatabaseDialect SupportedDialect => DatabaseDialect.SqlServer;

    public override RuleMetadata Metadata { get; } = new(
        "SMG022",
        Severity.Warning,
        "Clustered index or PRIMARY KEY on random UNIQUEIDENTIFIER",
        "A clustered PRIMARY KEY or clustered index on a non-sequential UNIQUEIDENTIFIER (Guid) inserts rows at random B-tree pages, causing severe page-split fragmentation, page-latch contention, and inflated storage.",
        "Use DEFAULT NEWSEQUENTIALID() / Guid.CreateVersion7(), make the GUID key NONCLUSTERED with a BIGINT IDENTITY clustered index, or suppress if intentional.",
        "B-Tree Page-Split Latch Contention & Write Amplification");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.ClusteredGuidKeys)
        {
            var detail = $"Table '{op.TableName}' defines a clustered {op.KeyKind} on UNIQUEIDENTIFIER column '{op.ColumnName}' without NEWSEQUENTIALID().";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class PostgresSetNotNullWithoutCheckRule : AstMigrationRule
{
    public override DatabaseDialect SupportedDialect => DatabaseDialect.PostgreSql;

    public override RuleMetadata Metadata { get; } = new(
        "SMG023",
        Severity.Warning,
        "PostgreSQL SET NOT NULL without pre-validated CHECK constraint",
        "Running ALTER TABLE ... ALTER COLUMN ... SET NOT NULL on a populated PostgreSQL table scans every row while holding an ACCESS EXCLUSIVE lock unless an existing validated CHECK (col IS NOT NULL) constraint proves non-nullability.",
        "Add CHECK (col IS NOT NULL) NOT VALID first, run VALIDATE CONSTRAINT (SHARE UPDATE EXCLUSIVE lock), then execute SET NOT NULL.",
        "ACCESS EXCLUSIVE (blocks reads + writes during full table scan)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.PostgresSetNotNulls)
        {
            if (parsed.WasTableCreatedEarlier(op.TableName, op.LineNumber))
                continue;

            if (parsed.IsNotNullPreValidated(op.TableName, op.ColumnName))
                continue;

            var detail = $"PostgreSQL ALTER TABLE '{op.TableName}' ALTER COLUMN '{op.ColumnName}' SET NOT NULL scans the entire table under ACCESS EXCLUSIVE lock without a validated CHECK constraint.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class DisabledConstraintOrTriggerRule : AstMigrationRule
{
    public override DatabaseDialect SupportedDialect => DatabaseDialect.SqlServer;

    public override RuleMetadata Metadata { get; } = new(
        "SMG024",
        Severity.Error,
        "Constraint or trigger left disabled or re-enabled untrusted",
        "Leaving NOCHECK CONSTRAINT or DISABLE TRIGGER active at the end of a migration (or re-enabling a constraint without WITH CHECK) silently disables referential integrity and prevents the SQL Server query optimizer from trusting the constraint.",
        "Re-enable constraints in the same migration with ALTER TABLE ... WITH CHECK CHECK CONSTRAINT <name> and re-enable triggers with ENABLE TRIGGER.",
        "Untrusted Constraint (is_not_trusted = 1) / Integrity Bypass");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.DisabledConstraintsOrTriggers)
        {
            var detail = op.ReEnabledUntrusted
                ? $"Constraint '{op.TargetName}' on '{op.TableName}' is re-enabled without WITH CHECK, leaving it untrusted by the SQL Server query optimizer."
                : $"{op.Kind} '{op.TargetName}' on '{op.TableName}' is disabled in this migration and never re-enabled.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class VolatileDefaultTableRewriteRule : AstMigrationRule
{
    public override DatabaseDialect SupportedDialect => DatabaseDialect.SqlServer;

    public override RuleMetadata Metadata { get; } = new(
        "SMG025",
        Severity.Warning,
        "NOT NULL column added with non-deterministic row-rewriting default",
        "While SQL Server adds constant NOT NULL defaults as an instant metadata-only operation, non-deterministic defaults like NEWID() or RAND() force SQL Server to physically rewrite every data page under an exclusive Sch-M lock.",
        "Add the column as NULL first, backfill values in TOP (5000) batches, then add the DEFAULT constraint for future inserts and alter to NOT NULL.",
        "Sch-M Lock (physically rewrites every data page)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.AddColumns)
        {
            if (!op.IsNotNull || string.IsNullOrEmpty(op.VolatileDefaultFunction))
                continue;

            if (parsed.WasTableCreatedEarlier(op.TableName, op.LineNumber))
                continue;

            var detail = $"Adding NOT NULL column '{op.ColumnName}' on '{op.TableName}' with {op.VolatileDefaultFunction} bypasses SQL Server metadata-only defaults and rewrites every row under a Sch-M lock.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class DestructiveDropRoutineOrViewRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG026",
        Severity.Warning,
        "Destructive DROP VIEW / PROCEDURE / FUNCTION without replacement",
        "Dropping a database view, stored procedure, or function in a forward migration without recreating it breaks active application instances that still query or execute it during rolling deployments.",
        "Prefer CREATE OR ALTER / CREATE OR REPLACE for updates, or decouple application callers in release vN before dropping the routine/view in release vN+1.",
        "Sch-M / ACCESS EXCLUSIVE (breaks active callers in rolling deploys)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.DroppedObjects)
        {
            if (parsed.WasObjectCreatedOrReplaced(op.ObjectKind, op.ObjectName))
                continue;

            var detail = $"Forward migration drops {op.ObjectKind} '{op.ObjectName}' without recreating it, risking runtime errors on active application pods.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.ObjectName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class OfflineIndexRebuildRule : AstMigrationRule
{
    public override DatabaseDialect SupportedDialect => DatabaseDialect.SqlServer;

    public override RuleMetadata Metadata { get; } = new(
        "SMG027",
        Severity.Warning,
        "SQL Server ALTER INDEX REBUILD without ONLINE = ON",
        "Running ALTER INDEX ... REBUILD without WITH (ONLINE = ON) holds blocking table/schema locks for the entire rebuild duration on SQL Server and Azure SQL.",
        "Add WITH (ONLINE = ON) on Azure SQL / SQL Server Enterprise, or use ALTER INDEX ... REORGANIZE for online defragmentation.",
        "Shared (S) / Sch-M Lock (blocks writes; clustered blocks reads)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.IndexRebuilds)
        {
            if (op.HasOnlineOn)
                continue;

            if (parsed.WasTableCreatedEarlier(op.TableName, op.LineNumber))
                continue;

            var detail = $"ALTER INDEX '{op.IndexName}' ON '{op.TableName}' REBUILD omits WITH (ONLINE = ON), blocking concurrent traffic during rebuild.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class PostgresTableRewriteMaintenanceRule : AstMigrationRule
{
    public override DatabaseDialect SupportedDialect => DatabaseDialect.PostgreSql;

    public override RuleMetadata Metadata { get; } = new(
        "SMG028",
        Severity.Warning,
        "PostgreSQL VACUUM FULL or CLUSTER inside migration",
        "VACUUM FULL and CLUSTER rewrite the entire table onto new disk files while holding an ACCESS EXCLUSIVE lock, blocking all SELECT and DML traffic and requiring up to 2x table disk space.",
        "Use standard VACUUM (ANALYZE) or pg_repack / pg_squeeze out-of-band instead of running VACUUM FULL or CLUSTER inside deployment migrations.",
        "ACCESS EXCLUSIVE (full table rewrite; blocks all reads + writes)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.TableRewrites)
        {
            var target = string.IsNullOrEmpty(op.TableName) ? "database tables" : $"table '{op.TableName}'";
            var detail = $"PostgreSQL {op.Command} on {target} acquires an ACCESS EXCLUSIVE lock and rewrites the entire table.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class ForeignKeyCascadeDeleteRule : AstMigrationRule
{
    public override RuleMetadata Metadata { get; } = new(
        "SMG029",
        Severity.Warning,
        "Foreign key with ON DELETE CASCADE added to existing table",
        "Adding ON DELETE CASCADE (ReferentialAction.Cascade) to an existing populated table risks accidental multi-table mass data deletion and lock escalation across child tables when a parent record is deleted.",
        "Prefer ReferentialAction.Restrict / NoAction on high-volume tables and delete child batches explicitly in application workflows, or suppress if cascade deletion is intentional.",
        "Cross-Table Exclusive (X) Lock Escalation & Cascade Deletion");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.AddForeignKeys)
        {
            if (!op.HasCascadeDelete)
                continue;

            if (parsed.WasTableCreatedEarlier(op.TableName, op.LineNumber))
                continue;

            var cols = op.Columns.Count > 0 ? string.Join(", ", op.Columns) : "foreign key";
            var detail = $"Foreign key on '{op.TableName}' ({cols}) enables ON DELETE CASCADE on an existing table; verify cascade blast radius and lock escalation.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TableName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}

internal sealed class PostgresNonConcurrentRefreshOrReindexRule : AstMigrationRule
{
    public override DatabaseDialect SupportedDialect => DatabaseDialect.PostgreSql;

    public override RuleMetadata Metadata { get; } = new(
        "SMG030",
        Severity.Warning,
        "PostgreSQL REFRESH MATERIALIZED VIEW or REINDEX without CONCURRENTLY",
        "Running REFRESH MATERIALIZED VIEW or REINDEX without CONCURRENTLY acquires an ACCESS EXCLUSIVE lock on the target relation, blocking all production SELECT queries until completion.",
        "Use REFRESH MATERIALIZED VIEW CONCURRENTLY (requires a UNIQUE index on the view) and REINDEX INDEX/TABLE CONCURRENTLY outside a transaction block.",
        "ACCESS EXCLUSIVE (blocks all SELECT reads + writes)");

    public override IEnumerable<MigrationFinding> Evaluate(string filePath, string content, MigrationFileKind kind, ParsedMigration parsed)
    {
        foreach (var op in parsed.PostgresBlockingMaintenances)
        {
            if (op.Command == "REFRESH MATERIALIZED VIEW" && parsed.WasObjectCreatedOrReplaced("MATERIALIZED VIEW", op.TargetName))
                continue;

            var target = string.IsNullOrEmpty(op.TargetName) ? "target object" : $"'{op.TargetName}'";
            var detail = $"PostgreSQL {op.Command} on {target} omits CONCURRENTLY, blocking all concurrent SELECT queries with an ACCESS EXCLUSIVE lock.";
            var finding = RuleCatalog.CreateFindingIfNotSuppressed(Metadata, filePath, content, op.LineNumber, detail, op.TargetName, parsed);
            if (finding is not null) yield return finding;
        }
    }
}
