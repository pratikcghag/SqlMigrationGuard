namespace SqlMigrationGuard.Core.Parsing;

/// <summary>
/// Tracks evolving schema state chronologically across multiple migration files in a repository
/// (tables, column types, indexes, and index column signatures, including eviction when tables or indexes are dropped)
/// to eliminate cross-file false positives and detect duplicate indexes or column-narrowing hazards across migrations.
/// </summary>
public sealed class SchemaTimeline
{
    public HashSet<string> KnownTables { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> IndexedColumns { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> IndexSignatures { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> IndexNameToSignature { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ColumnTypeSpec> ColumnTypes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> RandomGuidColumns { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ValidatedNotNullColumns { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, IReadOnlyList<string>> ConstraintNotNullColumns { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsColumnIndexed(string? tableName, string? columnName)
    {
        var col = ParsedMigration.NormalizeIdentifier(columnName);
        if (string.IsNullOrEmpty(col)) return false;
        var tbl = ParsedMigration.NormalizeIdentifier(tableName);
        if (!string.IsNullOrEmpty(tbl) && IndexedColumns.Contains($"{tbl}.{col}"))
            return true;
        return IndexedColumns.Contains(col);
    }

    public ColumnTypeSpec? FindColumnType(string? tableName, string? columnName)
    {
        var key = ParsedMigration.BuildColumnKey(tableName, columnName);
        return !string.IsNullOrEmpty(key) && ColumnTypes.TryGetValue(key, out var spec) ? spec : null;
    }

    public bool IsRandomGuidColumn(string? tableName, string? columnName)
    {
        var key = ParsedMigration.BuildColumnKey(tableName, columnName);
        return !string.IsNullOrEmpty(key) && RandomGuidColumns.Contains(key);
    }

    public string? FindDuplicateIndexSource(string? tableName, IReadOnlyList<string> columns)
    {
        var sig = BuildIndexSignature(tableName, columns);
        if (string.IsNullOrEmpty(sig)) return null;
        return IndexSignatures.TryGetValue(sig, out var existing) ? existing : null;
    }

    public string? FindIndexSignature(string? tableName, string? indexName)
    {
        var name = ParsedMigration.NormalizeIdentifier(indexName);
        if (string.IsNullOrEmpty(name)) return null;
        var tbl = ParsedMigration.NormalizeIdentifier(tableName);
        return IndexNameToSignature.TryGetValue(string.IsNullOrEmpty(tbl) ? name : $"{tbl}.{name}", out var sig) ? sig : null;
    }

    public void RecordMigration(string filePath, ParsedMigration parsed)
    {
        foreach (var tbl in parsed.CreatedTables)
            KnownTables.Add(tbl);

        // Evict dropped tables and their associated indexes/columns from timeline state.
        foreach (var dropTbl in parsed.DropTables)
        {
            var normTbl = ParsedMigration.NormalizeIdentifier(dropTbl.TableName);
            if (string.IsNullOrEmpty(normTbl)) continue;

            KnownTables.Remove(normTbl);
            IndexedColumns.RemoveWhere(k => k.StartsWith($"{normTbl}.", StringComparison.OrdinalIgnoreCase));
            RandomGuidColumns.RemoveWhere(k => k.StartsWith($"{normTbl}.", StringComparison.OrdinalIgnoreCase));
            ValidatedNotNullColumns.RemoveWhere(k => k.StartsWith($"{normTbl}.", StringComparison.OrdinalIgnoreCase));

            var droppedCols = ColumnTypes.Keys
                .Where(k => k.StartsWith($"{normTbl}.", StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var c in droppedCols)
                ColumnTypes.Remove(c);

            var droppedSigs = IndexSignatures.Keys
                .Where(k => k.StartsWith($"{normTbl}(", StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var s in droppedSigs)
                IndexSignatures.Remove(s);

            var droppedNames = IndexNameToSignature
                .Where(kvp => kvp.Value.StartsWith($"{normTbl}(", StringComparison.OrdinalIgnoreCase))
                .Select(kvp => kvp.Key)
                .ToList();
            foreach (var n in droppedNames)
                IndexNameToSignature.Remove(n);
        }

        foreach (var dropCol in parsed.DropColumns)
        {
            var key = ParsedMigration.BuildColumnKey(dropCol.TableName, dropCol.ColumnName);
            if (!string.IsNullOrEmpty(key))
            {
                ColumnTypes.Remove(key);
                RandomGuidColumns.Remove(key);
                ValidatedNotNullColumns.Remove(key);
            }
        }

        // Evict explicitly dropped indexes so re-creating an index in a later migration does not trigger false SMG019.
        foreach (var dropIdx in parsed.DropIndexes)
        {
            var normName = ParsedMigration.NormalizeIdentifier(dropIdx.IndexName);
            if (string.IsNullOrEmpty(normName)) continue;

            var normTbl = ParsedMigration.NormalizeIdentifier(dropIdx.TableName);
            var key = string.IsNullOrEmpty(normTbl) ? normName : $"{normTbl}.{normName}";

            if (IndexNameToSignature.TryGetValue(key, out var sig) || IndexNameToSignature.TryGetValue(normName, out sig))
            {
                IndexNameToSignature.Remove(key);
                IndexNameToSignature.Remove(normName);
                IndexSignatures.Remove(sig);
            }
        }

        foreach (var ct in parsed.DeclaredColumnTypes)
            ColumnTypes[ct.Key] = ct.Value;

        foreach (var alt in parsed.AlterColumns)
        {
            if (alt.NewTypeSpec is not null)
            {
                var key = ParsedMigration.BuildColumnKey(alt.TableName, alt.ColumnName);
                if (!string.IsNullOrEmpty(key))
                    ColumnTypes[key] = alt.NewTypeSpec;
            }
        }

        foreach (var ng in parsed.RandomGuidColumns)
            RandomGuidColumns.Add(ng);

        foreach (var constraint in parsed.ConstraintNotNullColumns)
            ConstraintNotNullColumns[constraint.Key] = constraint.Value;

        ValidatedNotNullColumns.UnionWith(parsed.ValidatedNotNullColumns);
        foreach (var constraint in parsed.ValidatedConstraints)
        {
            if (!ConstraintNotNullColumns.TryGetValue(constraint, out var columns)) continue;
            var table = constraint.Substring(0, constraint.IndexOf('.'));
            foreach (var column in columns)
                ValidatedNotNullColumns.Add(ParsedMigration.BuildColumnKey(table, column));
        }

        foreach (var idx in parsed.IndexedColumns)
            IndexedColumns.Add(idx);

        var fileName = Path.GetFileName(filePath);
        foreach (var idx in parsed.CreateIndexes)
        {
            var sig = BuildIndexSignature(idx.TableName, idx.Columns);
            if (string.IsNullOrEmpty(sig)) continue;

            IndexSignatures[sig] = $"{fileName}:{idx.LineNumber}";

            var normName = ParsedMigration.NormalizeIdentifier(idx.IndexName);
            if (!string.IsNullOrEmpty(normName))
            {
                var normTbl = ParsedMigration.NormalizeIdentifier(idx.TableName);
                IndexNameToSignature[normName] = sig;
                if (!string.IsNullOrEmpty(normTbl))
                    IndexNameToSignature[$"{normTbl}.{normName}"] = sig;
            }
        }
    }

    public static string BuildIndexSignature(string? tableName, IReadOnlyList<string> columns)
    {
        var tbl = ParsedMigration.NormalizeIdentifier(tableName);
        if (string.IsNullOrEmpty(tbl) || columns.Count == 0)
            return string.Empty;

        var normCols = columns
            .Select(ParsedMigration.NormalizeIdentifier)
            .Where(c => !string.IsNullOrEmpty(c))
            .ToArray();

        return normCols.Length == 0
            ? string.Empty
            : $"{tbl}({string.Join(",", normCols)})";
    }
}
