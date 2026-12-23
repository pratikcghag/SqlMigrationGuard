using System.Text.RegularExpressions;

namespace SqlMigrationGuard.Core.Parsing;

public sealed record ColumnTypeSpec(
    string Category,
    int? MaxLength,
    int? Precision,
    int? Scale,
    int? ByteWidth,
    string DisplayName)
{
    private static readonly Regex BoundedTypeRegex = new(
        @"^\s*([a-zA-Z0-9_ ]+?)\s*\(\s*(max|\d+)(?:\s*,\s*(\d+))?\s*\)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public bool IsNarrowingFrom(ColumnTypeSpec older)
    {
        if (!string.Equals(Category, older.Category, StringComparison.OrdinalIgnoreCase))
            return false;

        if (Category is "string" or "binary")
        {
            return MaxLength.HasValue && older.MaxLength.HasValue && MaxLength.Value < older.MaxLength.Value;
        }

        if (Category == "decimal")
        {
            if (!Precision.HasValue || !older.Precision.HasValue)
                return false;

            var newScale = Scale ?? 0;
            var oldScale = older.Scale ?? 0;
            var newIntDigits = Precision.Value - newScale;
            var oldIntDigits = older.Precision.Value - oldScale;
            return newIntDigits < oldIntDigits || newScale < oldScale || Precision.Value < older.Precision.Value;
        }

        if (Category is "int" or "float")
        {
            return ByteWidth.HasValue && older.ByteWidth.HasValue && ByteWidth.Value < older.ByteWidth.Value;
        }

        return false;
    }

    public static ColumnTypeSpec? TryParse(string? rawType)
    {
        if (string.IsNullOrWhiteSpace(rawType))
            return null;

        var trimmed = rawType!.Trim();
        var match = BoundedTypeRegex.Match(trimmed);
        if (match.Success)
        {
            var baseType = NormalizeBaseType(match.Groups[1].Value);
            var firstArg = match.Groups[2].Value;
            var secondArg = match.Groups[3].Success ? match.Groups[3].Value : null;

            if (IsStringBase(baseType))
            {
                var len = string.Equals(firstArg, "max", StringComparison.OrdinalIgnoreCase)
                    ? int.MaxValue
                    : int.TryParse(firstArg, out var parsedLen) ? parsedLen : (int?)null;
                return len.HasValue ? new ColumnTypeSpec("string", len, null, null, null, trimmed) : null;
            }

            if (IsBinaryBase(baseType))
            {
                var len = string.Equals(firstArg, "max", StringComparison.OrdinalIgnoreCase)
                    ? int.MaxValue
                    : int.TryParse(firstArg, out var parsedLen) ? parsedLen : (int?)null;
                return len.HasValue ? new ColumnTypeSpec("binary", len, null, null, null, trimmed) : null;
            }

            if (baseType is "decimal" or "numeric" && int.TryParse(firstArg, out var prec))
            {
                var scale = secondArg is not null && int.TryParse(secondArg, out var sc) ? sc : 0;
                return new ColumnTypeSpec("decimal", null, prec, scale, null, trimmed);
            }
        }

        var bare = NormalizeBaseType(trimmed);
        return bare switch
        {
            "text" or "ntext" or "longtext" or "mediumtext" or "citext" or "character varying" or "varchar" =>
                new ColumnTypeSpec("string", int.MaxValue, null, null, null, trimmed),
            "bytea" or "image" or "longblob" =>
                new ColumnTypeSpec("binary", int.MaxValue, null, null, null, trimmed),
            "bigint" or "int8" =>
                new ColumnTypeSpec("int", null, null, null, 8, trimmed),
            "int" or "integer" or "int4" =>
                new ColumnTypeSpec("int", null, null, null, 4, trimmed),
            "smallint" or "int2" =>
                new ColumnTypeSpec("int", null, null, null, 2, trimmed),
            "tinyint" =>
                new ColumnTypeSpec("int", null, null, null, 1, trimmed),
            "float" or "double precision" or "float8" =>
                new ColumnTypeSpec("float", null, null, null, 8, trimmed),
            "real" or "float4" =>
                new ColumnTypeSpec("float", null, null, null, 4, trimmed),
            _ => null
        };
    }

    private static bool IsStringBase(string baseType) =>
        baseType is "nvarchar" or "varchar" or "nchar" or "char" or "character varying" or "character" or "nvarchar2";

    private static bool IsBinaryBase(string baseType) =>
        baseType is "varbinary" or "binary";

    private static string NormalizeBaseType(string raw)
    {
        var parts = raw.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", parts).ToLowerInvariant();
    }
}

public sealed record MigrationBlockSpan(string MigrationId, int StartLine, int EndLine);

public sealed record CreateTableOp(string TableName, bool HasPrimaryKey, int LineNumber, bool FromEmbeddedSql = false);
public sealed record DropTableOp(string TableName, int LineNumber, bool FromEmbeddedSql = false);
public sealed record DropColumnOp(string? TableName, string? ColumnName, int LineNumber, bool FromEmbeddedSql = false);
public sealed record DropIndexOp(string? IndexName, string? TableName, bool IsOnlineOrConcurrent, int LineNumber, bool FromEmbeddedSql = false);
public sealed record TruncateTableOp(string TableName, int LineNumber, bool FromEmbeddedSql = false);
public sealed record AddColumnOp(string TableName, string ColumnName, bool IsNotNull, bool HasDefaultOrIdentity, bool IsUnboundedMax, int LineNumber, bool FromEmbeddedSql = false, string? VolatileDefaultFunction = null, ColumnTypeSpec? TypeSpec = null);
public sealed record AlterColumnOp(string? TableName, string? ColumnName, int LineNumber, bool FromEmbeddedSql = false, ColumnTypeSpec? NewTypeSpec = null, string? NarrowingDetail = null);
public sealed record CreateIndexOp(string? IndexName, string? TableName, IReadOnlyList<string> Columns, bool HasOnlineOn, bool HasConcurrently, bool IsTSqlSyntax, int LineNumber, bool FromEmbeddedSql = false, bool IsPostgreSqlSyntax = false, bool ReplacesExisting = false);
public sealed record AddForeignKeyOp(string? TableName, IReadOnlyList<string> Columns, int LineNumber, bool FromEmbeddedSql = false);
public sealed record RenameOp(string Kind, string? Target, int LineNumber, bool FromEmbeddedSql = false);
public sealed record AddConstraintOp(string? TableName, bool IsWithNoCheck, bool IsPrimaryKeyOrDefault, int LineNumber, bool FromEmbeddedSql = false);
public sealed record MutationOp(string Verb, string? TableName, bool HasWhereClause, bool HasBatchLimit, int LineNumber, bool FromEmbeddedSql = false);
public sealed record DynamicSqlOp(string Form, int LineNumber, bool FromEmbeddedSql = false);
public sealed record SelectStarOp(string Context, int LineNumber, bool FromEmbeddedSql = false);

// Operations behind SMG021 to SMG028
public sealed record ClusteredGuidKeyOp(string TableName, string ColumnName, string KeyKind, int LineNumber, bool FromEmbeddedSql = false);
public sealed record PostgresSetNotNullOp(string TableName, string ColumnName, int LineNumber, bool FromEmbeddedSql = false);
public sealed record DisabledConstraintOrTriggerOp(string Kind, string? TableName, string TargetName, bool ReEnabledUntrusted, int LineNumber, bool FromEmbeddedSql = false);
public sealed record DropObjectOp(string ObjectKind, string ObjectName, int LineNumber, bool FromEmbeddedSql = false);
public sealed record IndexRebuildOp(string IndexName, string? TableName, bool HasOnlineOn, int LineNumber, bool FromEmbeddedSql = false);
public sealed record TableRewriteOp(string Command, string? TableName, int LineNumber, bool FromEmbeddedSql = false);
public sealed record PostgresBlockingMaintenanceOp(string Command, string? TargetName, int LineNumber, bool FromEmbeddedSql = false);

/// <summary>
/// Unified AST-extracted representation of a migration file (EF Core C# via Roslyn, T-SQL via ScriptDom,
/// plus stateful schema context tracking tables, column types, idempotent blocks, and indexes).
/// </summary>
public sealed class ParsedMigration
{
    public HashSet<string> CreatedTables { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> CreatedTableLines { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> IndexedColumns { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ColumnTypeSpec> DeclaredColumnTypes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> RandomGuidColumns { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> CreatedOrReplacedObjects { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ValidatedNotNullColumns { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ValidatedConstraints { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Columns that each added constraint ("table.name") proves to be non-null. Most constraints prove none.</summary>
    public Dictionary<string, IReadOnlyList<string>> ConstraintNotNullColumns { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<MigrationBlockSpan> MigrationBlocks { get; } = [];
    public List<CreateTableOp> CreateTables { get; } = [];
    public List<DropTableOp> DropTables { get; } = [];
    public List<DropColumnOp> DropColumns { get; } = [];
    public List<DropIndexOp> DropIndexes { get; } = [];
    public List<TruncateTableOp> TruncateTables { get; } = [];
    public List<AddColumnOp> AddColumns { get; } = [];
    public List<AlterColumnOp> AlterColumns { get; } = [];
    public List<CreateIndexOp> CreateIndexes { get; } = [];
    public List<AddForeignKeyOp> AddForeignKeys { get; } = [];
    public List<RenameOp> Renames { get; } = [];
    public List<AddConstraintOp> AddConstraints { get; } = [];
    public List<MutationOp> Mutations { get; } = [];
    public List<DynamicSqlOp> DynamicSqlCalls { get; } = [];
    public List<SelectStarOp> SelectStars { get; } = [];

    public List<ClusteredGuidKeyOp> ClusteredGuidKeys { get; } = [];
    public List<PostgresSetNotNullOp> PostgresSetNotNulls { get; } = [];
    public List<DisabledConstraintOrTriggerOp> DisabledConstraintsOrTriggers { get; } = [];
    public List<DropObjectOp> DroppedObjects { get; } = [];
    public List<IndexRebuildOp> IndexRebuilds { get; } = [];
    public List<TableRewriteOp> TableRewrites { get; } = [];
    public List<PostgresBlockingMaintenanceOp> PostgresBlockingMaintenances { get; } = [];

    public bool HasBeginTransaction { get; set; }
    public bool HasXactAbortOn { get; set; }
    public bool HasLockTimeout { get; set; }
    public int DdlStatementCount { get; set; }
    public int FirstDdlLineNumber { get; set; }
    public bool UsedAstParser { get; set; }
    public SchemaTimeline? PriorTimeline { get; set; }

    public string? ResolveMigrationId(int lineNumber)
    {
        for (var i = 0; i < MigrationBlocks.Count; i++)
        {
            var block = MigrationBlocks[i];
            if (lineNumber >= block.StartLine && lineNumber <= block.EndLine)
                return block.MigrationId;
        }
        return null;
    }

    public void RecordCreatedTable(string? tableName, int lineNumber)
    {
        var norm = NormalizeIdentifier(tableName);
        if (string.IsNullOrEmpty(norm)) return;
        CreatedTables.Add(norm);
        if (!CreatedTableLines.ContainsKey(norm))
            CreatedTableLines.Add(norm, lineNumber);
    }

    public bool WasTableCreatedEarlier(string? tableName, int currentLine)
    {
        var norm = NormalizeIdentifier(tableName);
        if (string.IsNullOrEmpty(norm)
            || !CreatedTableLines.TryGetValue(norm, out var createdLine)
            || createdLine > currentLine)
        {
            return false;
        }

        // In bundled EF Core --idempotent scripts, each migration block runs in its own deployment window.
        // A table created in an earlier migration block is already populated when a later migration block alters it.
        if (MigrationBlocks.Count > 0)
        {
            var createdMig = ResolveMigrationId(createdLine);
            var currentMig = ResolveMigrationId(currentLine);
            if (createdMig is not null && currentMig is not null
                && !string.Equals(createdMig, currentMig, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public void RecordColumnType(string? tableName, string? columnName, ColumnTypeSpec? spec)
    {
        if (spec is null) return;
        var key = BuildColumnKey(tableName, columnName);
        if (!string.IsNullOrEmpty(key))
            DeclaredColumnTypes[key] = spec;
    }

    public ColumnTypeSpec? FindPriorColumnType(string? tableName, string? columnName)
    {
        var key = BuildColumnKey(tableName, columnName);
        if (string.IsNullOrEmpty(key)) return null;
        if (DeclaredColumnTypes.TryGetValue(key, out var local))
            return local;
        return PriorTimeline?.FindColumnType(tableName, columnName);
    }

    public void RecordRandomGuidColumn(string? tableName, string? columnName)
    {
        var key = BuildColumnKey(tableName, columnName);
        if (!string.IsNullOrEmpty(key))
            RandomGuidColumns.Add(key);
    }

    public bool IsRandomGuidColumn(string? tableName, string? columnName)
    {
        var key = BuildColumnKey(tableName, columnName);
        if (string.IsNullOrEmpty(key)) return false;
        return RandomGuidColumns.Contains(key)
            || PriorTimeline?.IsRandomGuidColumn(tableName, columnName) == true;
    }

    public void RecordCreatedObject(string objectKind, string? objectName)
    {
        var norm = NormalizeIdentifier(objectName);
        if (!string.IsNullOrEmpty(norm))
            CreatedOrReplacedObjects.Add(objectKind.ToUpperInvariant() + ":" + norm);
    }

    public bool WasObjectCreatedOrReplaced(string objectKind, string? objectName)
    {
        var norm = NormalizeIdentifier(objectName);
        return !string.IsNullOrEmpty(norm)
            && CreatedOrReplacedObjects.Contains(objectKind.ToUpperInvariant() + ":" + norm);
    }

    public void RecordConstraint(string? tableName, string? constraintName, IReadOnlyList<string> notNullColumns, bool isValidated)
    {
        var key = BuildColumnKey(tableName, constraintName);
        if (!string.IsNullOrEmpty(key))
            ConstraintNotNullColumns[key] = notNullColumns;
        if (!isValidated) return;
        foreach (var column in notNullColumns)
            ValidatedNotNullColumns.Add(BuildColumnKey(tableName, column));
    }

    public void RecordValidatedConstraint(string? tableName, string? constraintName)
    {
        var key = BuildColumnKey(tableName, constraintName);
        if (!string.IsNullOrEmpty(key))
            ValidatedConstraints.Add(key);
    }

    /// <summary>
    /// True when a validated CHECK already proves the column holds no NULL, so SET NOT NULL skips the table scan.
    /// A constraint validated here but never seen being added could cover any column, so it gets the benefit of the doubt.
    /// </summary>
    public bool IsNotNullPreValidated(string? tableName, string? columnName)
    {
        var key = BuildColumnKey(tableName, columnName);
        if (string.IsNullOrEmpty(key)) return false;
        if (ValidatedNotNullColumns.Contains(key) || PriorTimeline?.ValidatedNotNullColumns.Contains(key) == true)
            return true;

        var tablePrefix = NormalizeIdentifier(tableName) + ".";
        foreach (var constraint in ValidatedConstraints)
        {
            if (!constraint.StartsWith(tablePrefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!ConstraintNotNullColumns.TryGetValue(constraint, out var columns)
                && PriorTimeline?.ConstraintNotNullColumns.TryGetValue(constraint, out columns) != true)
            {
                return true;
            }
            if (columns!.Any(c => string.Equals(BuildColumnKey(tableName, c), key, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    public static string BuildColumnKey(string? tableName, string? columnName)
    {
        var tbl = NormalizeIdentifier(tableName);
        var col = NormalizeIdentifier(columnName);
        return string.IsNullOrEmpty(tbl) || string.IsNullOrEmpty(col) ? string.Empty : tbl + "." + col;
    }

    public void RecordIndexedColumn(string? tableName, string? columnName)
    {
        var col = NormalizeIdentifier(columnName);
        if (string.IsNullOrEmpty(col)) return;
        var tbl = NormalizeIdentifier(tableName);
        IndexedColumns.Add(col);
        if (!string.IsNullOrEmpty(tbl))
            IndexedColumns.Add($"{tbl}.{col}");
    }

    /// <summary>
    /// Records the index behind a primary key or unique constraint. Only the leading column can be searched
    /// on its own, and names like "Id" repeat in every table, so the column is never recorded without its table.
    /// </summary>
    public void RecordKey(string? tableName, IEnumerable<string?> columns)
    {
        var tbl = NormalizeIdentifier(tableName);
        var leading = NormalizeIdentifier(columns.FirstOrDefault());
        if (!string.IsNullOrEmpty(tbl) && !string.IsNullOrEmpty(leading))
            IndexedColumns.Add($"{tbl}.{leading}");
    }

    public bool IsColumnIndexed(string? tableName, string? columnName)
    {
        var col = NormalizeIdentifier(columnName);
        if (string.IsNullOrEmpty(col)) return false;
        var tbl = NormalizeIdentifier(tableName);
        if (!string.IsNullOrEmpty(tbl) && IndexedColumns.Contains($"{tbl}.{col}"))
            return true;
        if (IndexedColumns.Contains(col))
            return true;
        return PriorTimeline?.IsColumnIndexed(tableName, columnName) == true;
    }

    public void RecordDdl(int lineNumber)
    {
        DdlStatementCount++;
        if (FirstDdlLineNumber == 0 || lineNumber < FirstDdlLineNumber)
            FirstDdlLineNumber = lineNumber;
    }

    public void MergeFromEmbeddedSql(ParsedMigration embedded, int csharpBaseLine)
    {
        int MapLine(int sqlLine) => csharpBaseLine + Math.Max(0, sqlLine - 1);

        foreach (var created in embedded.CreatedTableLines)
            RecordCreatedTable(created.Key, MapLine(created.Value));
        foreach (var idx in embedded.IndexedColumns)
            IndexedColumns.Add(idx);
        foreach (var ct in embedded.DeclaredColumnTypes)
            DeclaredColumnTypes[ct.Key] = ct.Value;
        foreach (var ng in embedded.RandomGuidColumns)
            RandomGuidColumns.Add(ng);
        foreach (var obj in embedded.CreatedOrReplacedObjects)
            CreatedOrReplacedObjects.Add(obj);
        MergeConstraintsFrom(embedded);

        CreateTables.AddRange(embedded.CreateTables.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        DropTables.AddRange(embedded.DropTables.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        DropColumns.AddRange(embedded.DropColumns.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        DropIndexes.AddRange(embedded.DropIndexes.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        TruncateTables.AddRange(embedded.TruncateTables.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        AddColumns.AddRange(embedded.AddColumns.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        AlterColumns.AddRange(embedded.AlterColumns.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        CreateIndexes.AddRange(embedded.CreateIndexes.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        AddForeignKeys.AddRange(embedded.AddForeignKeys.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        Renames.AddRange(embedded.Renames.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        AddConstraints.AddRange(embedded.AddConstraints.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        Mutations.AddRange(embedded.Mutations.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        DynamicSqlCalls.AddRange(embedded.DynamicSqlCalls.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        SelectStars.AddRange(embedded.SelectStars.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));

        ClusteredGuidKeys.AddRange(embedded.ClusteredGuidKeys.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        PostgresSetNotNulls.AddRange(embedded.PostgresSetNotNulls.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        DisabledConstraintsOrTriggers.AddRange(embedded.DisabledConstraintsOrTriggers.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        DroppedObjects.AddRange(embedded.DroppedObjects.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        IndexRebuilds.AddRange(embedded.IndexRebuilds.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        TableRewrites.AddRange(embedded.TableRewrites.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));
        PostgresBlockingMaintenances.AddRange(embedded.PostgresBlockingMaintenances.Select(x => x with { LineNumber = MapLine(x.LineNumber), FromEmbeddedSql = true }));

        HasBeginTransaction |= embedded.HasBeginTransaction;
        HasXactAbortOn |= embedded.HasXactAbortOn;
        HasLockTimeout |= embedded.HasLockTimeout;
        DdlStatementCount += embedded.DdlStatementCount;
        if (embedded.FirstDdlLineNumber > 0)
        {
            var mapped = MapLine(embedded.FirstDdlLineNumber);
            if (FirstDdlLineNumber == 0 || mapped < FirstDdlLineNumber)
                FirstDdlLineNumber = mapped;
        }
    }

    /// <summary>Copies over operations found on lines where this migration has none of the same kind.</summary>
    internal void MergeMissingFrom(ParsedMigration other)
    {
        foreach (var created in other.CreatedTableLines)
            RecordCreatedTable(created.Key, created.Value);
        foreach (var column in other.IndexedColumns)
            IndexedColumns.Add(column);
        foreach (var ct in other.DeclaredColumnTypes)
        {
            if (!DeclaredColumnTypes.ContainsKey(ct.Key))
                DeclaredColumnTypes[ct.Key] = ct.Value;
        }
        foreach (var ng in other.RandomGuidColumns)
            RandomGuidColumns.Add(ng);
        foreach (var obj in other.CreatedOrReplacedObjects)
            CreatedOrReplacedObjects.Add(obj);
        MergeConstraintsFrom(other);
        foreach (var block in other.MigrationBlocks)
        {
            if (!MigrationBlocks.Any(b => string.Equals(b.MigrationId, block.MigrationId, StringComparison.OrdinalIgnoreCase) && b.StartLine == block.StartLine))
                MigrationBlocks.Add(block);
        }

        for (var i = 0; i < AlterColumns.Count; i++)
        {
            if (AlterColumns[i].NewTypeSpec is null)
            {
                var richer = other.AlterColumns.FirstOrDefault(c => c.LineNumber == AlterColumns[i].LineNumber && c.NewTypeSpec is not null);
                if (richer is not null)
                    AlterColumns[i] = AlterColumns[i] with { NewTypeSpec = richer.NewTypeSpec };
            }
        }

        AddMissing(CreateTables, other.CreateTables, x => x.LineNumber);
        AddMissing(DropTables, other.DropTables, x => x.LineNumber);
        AddMissing(DropColumns, other.DropColumns, x => x.LineNumber);
        AddMissing(DropIndexes, other.DropIndexes, x => x.LineNumber);
        AddMissing(TruncateTables, other.TruncateTables, x => x.LineNumber);
        AddMissing(AddColumns, other.AddColumns, x => x.LineNumber);
        AddMissing(AlterColumns, other.AlterColumns, x => x.LineNumber);
        AddMissing(CreateIndexes, other.CreateIndexes, x => x.LineNumber);
        AddMissing(AddForeignKeys, other.AddForeignKeys, x => x.LineNumber);
        AddMissing(Renames, other.Renames, x => x.LineNumber);
        AddMissing(AddConstraints, other.AddConstraints, x => x.LineNumber);
        AddMissing(Mutations, other.Mutations, x => x.LineNumber);
        AddMissing(SelectStars, other.SelectStars, x => x.LineNumber);

        AddMissing(ClusteredGuidKeys, other.ClusteredGuidKeys, x => x.LineNumber);
        AddMissing(PostgresSetNotNulls, other.PostgresSetNotNulls, x => x.LineNumber);
        AddMissing(DisabledConstraintsOrTriggers, other.DisabledConstraintsOrTriggers, x => x.LineNumber);
        AddMissing(DroppedObjects, other.DroppedObjects, x => x.LineNumber);
        AddMissing(IndexRebuilds, other.IndexRebuilds, x => x.LineNumber);
        AddMissing(TableRewrites, other.TableRewrites, x => x.LineNumber);
        AddMissing(PostgresBlockingMaintenances, other.PostgresBlockingMaintenances, x => x.LineNumber);

        HasLockTimeout |= other.HasLockTimeout;
        DdlStatementCount = Math.Max(DdlStatementCount, other.DdlStatementCount);
        if (other.FirstDdlLineNumber > 0 && (FirstDdlLineNumber == 0 || other.FirstDdlLineNumber < FirstDdlLineNumber))
            FirstDdlLineNumber = other.FirstDdlLineNumber;
    }

    private void MergeConstraintsFrom(ParsedMigration other)
    {
        ValidatedNotNullColumns.UnionWith(other.ValidatedNotNullColumns);
        ValidatedConstraints.UnionWith(other.ValidatedConstraints);
        foreach (var constraint in other.ConstraintNotNullColumns)
            ConstraintNotNullColumns[constraint.Key] = constraint.Value;
    }

    /// <summary>Forgets every operation on the tables that match.</summary>
    internal void RemoveOperationsOn(Func<string?, bool> matches)
    {
        var removedDdl = CreateTables.RemoveAll(x => matches(x.TableName))
            + DropTables.RemoveAll(x => matches(x.TableName))
            + TruncateTables.RemoveAll(x => matches(x.TableName))
            + CreateIndexes.RemoveAll(x => matches(x.TableName))
            + DropIndexes.RemoveAll(x => matches(x.TableName))
            + AlterColumns.RemoveAll(x => matches(x.TableName))
            + IndexRebuilds.RemoveAll(x => matches(x.TableName));
        DdlStatementCount = Math.Max(0, DdlStatementCount - removedDdl);

        DropColumns.RemoveAll(x => matches(x.TableName));
        AddColumns.RemoveAll(x => matches(x.TableName));
        AddForeignKeys.RemoveAll(x => matches(x.TableName));
        AddConstraints.RemoveAll(x => matches(x.TableName));
        Mutations.RemoveAll(x => matches(x.TableName));
        ClusteredGuidKeys.RemoveAll(x => matches(x.TableName));
        PostgresSetNotNulls.RemoveAll(x => matches(x.TableName));
        DisabledConstraintsOrTriggers.RemoveAll(x => matches(x.TableName));
        TableRewrites.RemoveAll(x => matches(x.TableName));
    }

    private static void AddMissing<T>(List<T> target, List<T> candidates, Func<T, int> line)
    {
        var knownLines = new HashSet<int>(target.Select(line));
        target.AddRange(candidates.Where(c => !knownLines.Contains(line(c))));
    }

    public static string NormalizeIdentifier(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var cleaned = raw!.Trim().Replace("[", "").Replace("]", "").Replace("\"", "").Replace("`", "");
        var lastDot = cleaned.LastIndexOf('.');
        return lastDot >= 0 && lastDot + 1 < cleaned.Length
            ? cleaned.Substring(lastDot + 1)
            : cleaned;
    }
}
