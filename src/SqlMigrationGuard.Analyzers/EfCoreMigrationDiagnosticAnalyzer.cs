using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using SqlMigrationGuard.Core.Parsing;

namespace SqlMigrationGuard.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class EfCoreMigrationDiagnosticAnalyzer : DiagnosticAnalyzer
{
    private const string Category = "MigrationSafety";
    private const string HelpBase = "https://pratikcghag.github.io/SqlMigrationGuard/#";

    public static readonly DiagnosticDescriptor SMG001 = Create("SMG001", "Destructive DROP TABLE detected",
        "{0} Use expand-and-contract: decouple code first, archive data, then drop in a later release.", DiagnosticSeverity.Error);

    public static readonly DiagnosticDescriptor SMG002 = Create("SMG002", "Destructive DROP COLUMN detected",
        "{0} Remove all application references and deploy first, then drop the column in a subsequent migration.", DiagnosticSeverity.Error);

    public static readonly DiagnosticDescriptor SMG003 = Create("SMG003", "TRUNCATE TABLE detected in migration",
        "{0} Avoid TRUNCATE TABLE in automated migrations; use batched DELETE or an operational runbook.", DiagnosticSeverity.Error);

    public static readonly DiagnosticDescriptor SMG004 = Create("SMG004", "Non-nullable column added without default value",
        "{0} Add the column as nullable first, backfill existing rows in batches, then enforce NOT NULL.", DiagnosticSeverity.Error);

    public static readonly DiagnosticDescriptor SMG005 = Create("SMG005", "CREATE INDEX without ONLINE = ON / CONCURRENTLY",
        "{0} Use WITH (ONLINE = ON) or CONCURRENTLY on large tables to avoid write-blocking locks.", DiagnosticSeverity.Warning);

    public static readonly DiagnosticDescriptor SMG006 = Create("SMG006", "ALTER COLUMN lock / table-rebuild hazard",
        "{0} Verify whether the change is metadata-only; for type changes on large tables, use an expand-and-contract shadow column.", DiagnosticSeverity.Warning);

    public static readonly DiagnosticDescriptor SMG007 = Create("SMG007", "Foreign key added without a matching index",
        "{0} Add a corresponding CreateIndex(...) on the foreign key column(s) in the same migration.", DiagnosticSeverity.Warning);

    public static readonly DiagnosticDescriptor SMG008 = Create("SMG008", "In-place rename breaks zero-downtime deployments",
        "{0} Add the new column/table, dual-write during transition, deploy app changes, then drop the old identifier later.", DiagnosticSeverity.Warning);

    public static readonly DiagnosticDescriptor SMG010 = Create("SMG010", "Unbounded UPDATE / DELETE without WHERE clause",
        "{0} Add an explicit WHERE filter or batch updates in chunks.", DiagnosticSeverity.Error);

    public static readonly DiagnosticDescriptor SMG012 = Create("SMG012", "Dynamic SQL execution inside migration",
        "{0} Prefer explicit, static DDL statements in migrations so automated gates can verify safety.", DiagnosticSeverity.Warning);

    public static readonly DiagnosticDescriptor SMG015 = Create("SMG015", "DROP INDEX detected in migration",
        "{0} Verify index usage stats and drop with ONLINE = ON or CONCURRENTLY.", DiagnosticSeverity.Warning);

    public static readonly DiagnosticDescriptor SMG017 = Create("SMG017", "Unbounded NVARCHAR(MAX) / VARCHAR(MAX) column added",
        "{0} Specify an explicit bounded length (e.g. [MaxLength(256)]) unless storing large payloads.", DiagnosticSeverity.Info);

    public static readonly DiagnosticDescriptor SMG018 = Create("SMG018", "SELECT * used in schema object or INSERT",
        "{0} List column names explicitly in CREATE VIEW and INSERT ... SELECT statements.", DiagnosticSeverity.Warning);

    public static readonly DiagnosticDescriptor SMG019 = Create("SMG019", "Duplicate / redundant index on same table and columns",
        "{0} Reuse the existing index or consolidate covering INCLUDE columns.", DiagnosticSeverity.Warning);

    public static readonly DiagnosticDescriptor SMG020 = Create("SMG020", "CREATE TABLE missing PRIMARY KEY",
        "{0} Define an explicit PRIMARY KEY constraint on every table created in migrations.", DiagnosticSeverity.Warning);

    public static readonly DiagnosticDescriptor SMG021 = Create("SMG021", "Column length narrowing or precision reduction",
        "{0} Pre-check MAX(LEN(col)) or use an expand-and-contract shadow column to prevent truncation failure.", DiagnosticSeverity.Warning);

    public static readonly DiagnosticDescriptor SMG022 = Create("SMG022", "Clustered index or PRIMARY KEY on random UNIQUEIDENTIFIER",
        "{0} Use DEFAULT NEWSEQUENTIALID() / Guid.CreateVersion7() or mark the GUID key NONCLUSTERED.", DiagnosticSeverity.Warning);

    public static readonly DiagnosticDescriptor SMG024 = Create("SMG024", "Constraint or trigger left disabled or re-enabled untrusted",
        "{0} Re-enable constraints with WITH CHECK CHECK CONSTRAINT and re-enable triggers before exiting.", DiagnosticSeverity.Error);

    public static readonly DiagnosticDescriptor SMG025 = Create("SMG025", "NOT NULL column added with non-deterministic row-rewriting default",
        "{0} Add the column as NULL first, backfill in TOP (5000) batches, then enforce NOT NULL.", DiagnosticSeverity.Warning);

    public static readonly DiagnosticDescriptor SMG026 = Create("SMG026", "Destructive DROP VIEW / PROCEDURE / FUNCTION without replacement",
        "{0} Prefer CREATE OR ALTER / CREATE OR REPLACE or decouple callers one release before dropping.", DiagnosticSeverity.Warning);

    public static readonly DiagnosticDescriptor SMG027 = Create("SMG027", "SQL Server ALTER INDEX REBUILD without ONLINE = ON",
        "{0} Add WITH (ONLINE = ON) or use ALTER INDEX ... REORGANIZE to avoid blocking table locks.", DiagnosticSeverity.Warning);

    public static readonly DiagnosticDescriptor SMG029 = Create("SMG029", "Foreign key with ON DELETE CASCADE added to existing table",
        "{0} Prefer ReferentialAction.Restrict / NoAction on populated tables to avoid cascade lock escalation.", DiagnosticSeverity.Warning);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(
        SMG001, SMG002, SMG003, SMG004, SMG005, SMG006, SMG007, SMG008,
        SMG010, SMG012, SMG015, SMG017, SMG018, SMG019, SMG020,
        SMG021, SMG022, SMG024, SMG025, SMG026, SMG027, SMG029);

    private static DiagnosticDescriptor Create(string id, string title, string messageFormat, DiagnosticSeverity severity) =>
        new(id, title, messageFormat, Category, severity, isEnabledByDefault: true, helpLinkUri: HelpBase + id);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(AnalyzeUpMethod, SyntaxKind.MethodDeclaration);
    }

    private static void AnalyzeUpMethod(SyntaxNodeAnalysisContext context)
    {
        var method = (MethodDeclarationSyntax)context.Node;
        if (method.Identifier.ValueText != "Up")
            return;

        var filePath = method.SyntaxTree.FilePath ?? string.Empty;
        if (filePath.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith("ModelSnapshot.cs", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var hasMigrationBuilderParam = method.ParameterList.Parameters.Any(p =>
            p.Type != null && p.Type.ToString().IndexOf("MigrationBuilder", StringComparison.Ordinal) >= 0);
        if (!hasMigrationBuilderParam)
            return;

        var sourceText = method.SyntaxTree.GetText(context.CancellationToken);
        var fullText = sourceText.ToString();
        var lines = fullText.Replace("\r\n", "\n").Split('\n');

        var root = method.SyntaxTree.GetRoot(context.CancellationToken);
        var constants = CollectConstants(root);
        var createdTables = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var indexedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nonSequentialGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexSignatures = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var database = EfCoreColumnChange.DetectDatabase(root);
        var pendingFks = new List<(InvocationExpressionSyntax Node, string? Table, List<string> Columns, bool HasCascade, int Line)>();

        // A primary key or unique constraint has an index of its own, searchable by its leading column.
        void RecordKey(string tbl, IEnumerable<string> columns)
        {
            var leading = NormalizeId(columns.FirstOrDefault());
            if (!string.IsNullOrEmpty(tbl) && !string.IsNullOrEmpty(leading))
                indexedColumns.Add(tbl + "." + leading);
        }

        // First pass: collect created tables, non-sequential GUID columns, and indexes so order within Up() is handled accurately.
        foreach (var invocation in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var name = GetMethodName(invocation);
            if (name is null) continue;

            var line = GetLineNumber(invocation);
            var args = invocation.ArgumentList.Arguments;

            if (name == "CreateTable")
            {
                var rawTbl = GetStringArg(args, "name", 0, constants);
                var tbl = NormalizeId(rawTbl);
                if (!string.IsNullOrEmpty(tbl) && !createdTables.ContainsKey(tbl))
                    createdTables[tbl] = line;

                CollectNonSequentialGuidsFromCreateTable(invocation, tbl, database, constants, nonSequentialGuids);

                foreach (var key in GetArgument(args, "constraints", -1)?.Expression.DescendantNodes().OfType<InvocationExpressionSyntax>() ?? [])
                {
                    if (GetMethodName(key) is "PrimaryKey" or "UniqueConstraint")
                        RecordKey(tbl, GetKeyColumns(key));
                }
            }
            else if (name == "AddColumn")
            {
                var col = NormalizeId(GetStringArg(args, "name", 0, constants));
                var tbl = NormalizeId(GetStringArg(args, "table", 1, constants));
                var typeArg = GetStringArg(args, "type", -1, constants);
                var defaultSql = GetStringArg(args, "defaultValueSql", -1, constants);
                if (!string.IsNullOrEmpty(tbl) && !string.IsNullOrEmpty(col)
                    && IsSqlServerGuidColumn(invocation, typeArg, database)
                    && !ContainsNewSequentialId(defaultSql))
                {
                    nonSequentialGuids.Add(tbl + "." + col);
                }
            }
            else if (name is "AddPrimaryKey" or "AddUniqueConstraint")
            {
                RecordKey(NormalizeId(GetStringArg(args, "table", 1, constants)), GetStringOrArrayArg(args, "column", "columns", constants));
            }
            else if (name == "CreateIndex")
            {
                var tbl = NormalizeId(GetStringArg(args, "table", 1, constants));
                var cols = GetStringOrArrayArg(args, "column", "columns", constants);
                foreach (var c in cols)
                {
                    var normCol = NormalizeId(c);
                    if (string.IsNullOrEmpty(normCol)) continue;
                    indexedColumns.Add(normCol);
                    if (!string.IsNullOrEmpty(tbl))
                        indexedColumns.Add(tbl + "." + normCol);
                }
            }
        }

        // Second pass: emit diagnostics.
        foreach (var invocation in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var name = GetMethodName(invocation);
            if (name is null) continue;

            var line = GetLineNumber(invocation);
            var args = invocation.ArgumentList.Arguments;

            switch (name)
            {
                case "CreateTable":
                {
                    var tbl = GetStringArg(args, "name", 0, constants) ?? string.Empty;
                    var normTbl = NormalizeId(tbl);
                    var constraintsArg = GetArgument(args, "constraints", -1);
                    var pkCalls = constraintsArg != null
                        ? constraintsArg.Expression.DescendantNodes()
                            .OfType<InvocationExpressionSyntax>()
                            .Where(inv => GetMethodName(inv) == "PrimaryKey")
                            .ToList()
                        : new List<InvocationExpressionSyntax>();

                    if (pkCalls.Count == 0)
                    {
                        ReportIfNotSuppressed(context, SMG020, invocation, lines, line,
                            string.IsNullOrEmpty(tbl)
                                ? "CREATE TABLE defines no PRIMARY KEY constraint."
                                : $"Table '{tbl}' is created without a PRIMARY KEY constraint.");
                    }
                    else
                    {
                        foreach (var pk in pkCalls)
                        {
                            var pkCols = GetKeyColumns(pk).ToList();
                            if (!IsExplicitlyNonClustered(pk) && pkCols.Count > 0 && !string.IsNullOrEmpty(normTbl))
                            {
                                var lead = NormalizeId(pkCols[0]);
                                if (nonSequentialGuids.Contains(normTbl + "." + lead))
                                {
                                    var pkLine = GetLineNumber(pk);
                                    ReportIfNotSuppressed(context, SMG022, pk, lines, pkLine,
                                        $"Table '{tbl}' defines a clustered PRIMARY KEY on UNIQUEIDENTIFIER column '{pkCols[0]}' without NEWSEQUENTIALID().");
                                }
                            }
                        }
                    }
                    break;
                }

                case "DropTable":
                {
                    var tbl = GetStringArg(args, "name", 0, constants);
                    ReportIfNotSuppressed(context, SMG001, invocation, lines, line,
                        string.IsNullOrEmpty(tbl)
                            ? "Forward migration drops a database table."
                            : $"Forward migration drops table '{tbl}'.");
                    break;
                }

                case "DropColumn":
                {
                    var col = GetStringArg(args, "name", 0, constants);
                    ReportIfNotSuppressed(context, SMG002, invocation, lines, line,
                        string.IsNullOrEmpty(col)
                            ? "Forward migration drops a column."
                            : $"Forward migration drops column '{col}'.");
                    break;
                }

                case "AddColumn":
                {
                    var col = GetStringArg(args, "name", 0, constants) ?? string.Empty;
                    var tbl = GetStringArg(args, "table", 1, constants) ?? string.Empty;
                    var normTbl = NormalizeId(tbl);
                    var isNewTable = !string.IsNullOrEmpty(normTbl)
                        && createdTables.TryGetValue(normTbl, out var createdLine)
                        && createdLine <= line;

                    var isNotNull = IsBoolFalse(args, "nullable");
                    var defaultSql = GetStringArg(args, "defaultValueSql", -1, constants);
                    var hasDefault = HasNamed(args, "defaultValue")
                        || defaultSql != null
                        || HasNamed(args, "computedColumnSql")
                        || IsGeneratedByDatabase(invocation);

                    if (isNotNull && !hasDefault && !isNewTable)
                    {
                        ReportIfNotSuppressed(context, SMG004, invocation, lines, line,
                            $"EF Core AddColumn '{col}' on '{tbl}' specifies nullable: false without defaultValue or defaultValueSql.");
                    }

                    var volatileFn = isNotNull ? ExtractVolatileDefaultSql(defaultSql) : null;
                    if (volatileFn != null && !isNewTable)
                    {
                        ReportIfNotSuppressed(context, SMG025, invocation, lines, line,
                            $"Adding NOT NULL column '{col}' on '{tbl}' with {volatileFn} rewrites every row under a Sch-M lock.");
                    }

                    var typeArg = GetStringArg(args, "type", -1, constants);
                    if (typeArg != null && (typeArg.Equals("nvarchar(max)", StringComparison.OrdinalIgnoreCase)
                        || typeArg.Equals("varchar(max)", StringComparison.OrdinalIgnoreCase)))
                    {
                        ReportIfNotSuppressed(context, SMG017, invocation, lines, line,
                            $"Column '{col}' uses unbounded {typeArg.ToUpperInvariant()}.");
                    }
                    break;
                }

                case "AlterColumn":
                {
                    var col = GetStringArg(args, "name", 0, constants);
                    var tbl = NormalizeId(GetStringArg(args, "table", 1, constants));
                    var isNewTable = !string.IsNullOrEmpty(tbl)
                        && createdTables.TryGetValue(tbl, out var createdLine)
                        && createdLine <= line;

                    if (!isNewTable)
                    {
                        if (!EfCoreColumnChange.IsMetadataOnly(invocation, database))
                        {
                            ReportIfNotSuppressed(context, SMG006, invocation, lines, line,
                                string.IsNullOrEmpty(col)
                                    ? "Migration alters an existing column definition."
                                    : $"Migration alters existing column '{col}'.");
                        }

                        if (EfCoreColumnChange.TryDescribeNarrowing(invocation, out var narrowingDetail))
                        {
                            ReportIfNotSuppressed(context, SMG021, invocation, lines, line, narrowingDetail);
                        }
                    }
                    break;
                }

                case "CreateIndex":
                {
                    var rawTbl = GetStringArg(args, "table", 1, constants);
                    var tbl = NormalizeId(rawTbl);
                    var rawIdx = GetStringArg(args, "name", 0, constants);
                    var rawCols = GetStringOrArrayArg(args, "column", "columns", constants);
                    var cols = rawCols
                        .Select(NormalizeId)
                        .Where(c => !string.IsNullOrEmpty(c))
                        .ToList();

                    if (!string.IsNullOrEmpty(tbl) && cols.Count > 0)
                    {
                        var sig = $"{tbl}({string.Join(",", cols)})";
                        var isDuplicate = indexSignatures.ContainsKey(sig);
                        indexSignatures[sig] = NormalizeId(rawIdx);
                        if (isDuplicate)
                        {
                            ReportIfNotSuppressed(context, SMG019, invocation, lines, line,
                                $"Duplicate index on {sig} detected in the same migration.");
                        }

                        if (IsExplicitlyClustered(invocation) && nonSequentialGuids.Contains(tbl + "." + cols[0]))
                        {
                            ReportIfNotSuppressed(context, SMG022, invocation, lines, line,
                                $"Table '{rawTbl}' defines a clustered index on UNIQUEIDENTIFIER column '{rawCols[0]}' without NEWSEQUENTIALID().");
                        }
                    }
                    break;
                }

                case "AddPrimaryKey":
                {
                    var rawTbl = GetStringArg(args, "table", 1, constants);
                    var tbl = NormalizeId(rawTbl);
                    var rawCols = GetStringOrArrayArg(args, "column", "columns", constants);
                    if (!IsExplicitlyNonClustered(invocation) && !string.IsNullOrEmpty(tbl) && rawCols.Count > 0)
                    {
                        var lead = NormalizeId(rawCols[0]);
                        if (nonSequentialGuids.Contains(tbl + "." + lead))
                        {
                            ReportIfNotSuppressed(context, SMG022, invocation, lines, line,
                                $"Table '{rawTbl}' defines a clustered PRIMARY KEY on UNIQUEIDENTIFIER column '{rawCols[0]}' without NEWSEQUENTIALID().");
                        }
                    }
                    break;
                }

                case "AddForeignKey":
                {
                    var tbl = GetStringArg(args, "table", 1, constants);
                    var cols = GetStringOrArrayArg(args, "column", "columns", constants);
                    var hasCascade = IsCascadeReferentialAction(GetArgument(args, "onDelete", -1));
                    pendingFks.Add((invocation, tbl, cols, hasCascade, line));
                    break;
                }

                case "RenameTable":
                case "RenameColumn":
                {
                    var target = GetStringArg(args, "name", 0, constants);
                    ReportIfNotSuppressed(context, SMG008, invocation, lines, line,
                        string.IsNullOrEmpty(target)
                            ? $"In-place {name} detected."
                            : $"In-place {name} on '{target}' detected.");
                    break;
                }

                case "DropIndex":
                {
                    var idx = GetStringArg(args, "name", 0, constants);
                    foreach (var dropped in indexSignatures.Where(s => string.Equals(s.Value, NormalizeId(idx), StringComparison.OrdinalIgnoreCase)).ToList())
                        indexSignatures.Remove(dropped.Key);
                    ReportIfNotSuppressed(context, SMG015, invocation, lines, line,
                        string.IsNullOrEmpty(idx)
                            ? "Migration drops an index offline."
                            : $"Migration drops index '{idx}' offline.");
                    break;
                }

                case "Sql":
                {
                    var sqlArg = GetArgument(args, "sql", 0);
                    var rawSql = ExtractString(sqlArg?.Expression, constants);
                    if (!string.IsNullOrWhiteSpace(rawSql))
                    {
                        AnalyzeEmbeddedSql(context, invocation, rawSql!, lines, line);
                    }
                    break;
                }
            }
        }

        foreach (var fk in pendingFks)
        {
            var normTbl = NormalizeId(fk.Table);
            var isNewTable = !string.IsNullOrEmpty(normTbl)
                && createdTables.TryGetValue(normTbl, out var createdLine)
                && createdLine <= fk.Line;

            var allIndexed = fk.Columns.Count > 0 && fk.Columns.All(c =>
            {
                var normCol = NormalizeId(c);
                return indexedColumns.Contains(normCol)
                    || (!string.IsNullOrEmpty(normTbl) && indexedColumns.Contains(normTbl + "." + normCol));
            });

            if (!allIndexed)
            {
                var label = fk.Columns.Count > 0 ? string.Join(", ", fk.Columns) : "foreign key";
                ReportIfNotSuppressed(context, SMG007, fk.Node, lines, fk.Line,
                    $"Foreign key on '{label}' has no matching CreateIndex in this migration.");
            }

            if (fk.HasCascade && !isNewTable)
            {
                var label = fk.Columns.Count > 0 ? string.Join(", ", fk.Columns) : "foreign key";
                ReportIfNotSuppressed(context, SMG029, fk.Node, lines, fk.Line,
                    $"Foreign key on '{fk.Table}' ({label}) enables ON DELETE CASCADE on an existing table.");
            }
        }
    }

    private static void AnalyzeEmbeddedSql(
        SyntaxNodeAnalysisContext context,
        InvocationExpressionSyntax invocation,
        string sql,
        string[] lines,
        int line)
    {
        // Same engine as the CLI, so the IDE and CI agree about raw SQL.
        var parsed = TSqlAstAnalyzer.Parse(sql);

        void Report(DiagnosticDescriptor rule, bool found, string detail)
        {
            if (found) ReportIfNotSuppressed(context, rule, invocation, lines, line, detail);
        }

        Report(SMG001, parsed.DropTables.Count > 0, "Embedded migrationBuilder.Sql() drops a table.");
        Report(SMG002, parsed.DropColumns.Count > 0, "Embedded migrationBuilder.Sql() drops a column.");
        Report(SMG003, parsed.TruncateTables.Count > 0, "Embedded migrationBuilder.Sql() executes TRUNCATE TABLE.");
        Report(SMG005,
            parsed.CreateIndexes.Any(i => !i.HasOnlineOn && !i.HasConcurrently && !parsed.WasTableCreatedEarlier(i.TableName, i.LineNumber)),
            "Embedded CREATE INDEX omits WITH (ONLINE = ON) / CONCURRENTLY.");
        Report(SMG012, parsed.DynamicSqlCalls.Count > 0, "Embedded migrationBuilder.Sql() executes dynamic SQL.");
        Report(SMG018, parsed.SelectStars.Count > 0, "Embedded migrationBuilder.Sql() uses SELECT * in a view or INSERT.");
        Report(SMG022, parsed.ClusteredGuidKeys.Count > 0, "Embedded migrationBuilder.Sql() creates a clustered key on a non-sequential UNIQUEIDENTIFIER.");
        Report(SMG024, parsed.DisabledConstraintsOrTriggers.Count > 0, "Embedded migrationBuilder.Sql() leaves a constraint or trigger disabled or untrusted.");
        Report(SMG025,
            parsed.AddColumns.Any(c => c.IsNotNull && !string.IsNullOrEmpty(c.VolatileDefaultFunction) && !parsed.WasTableCreatedEarlier(c.TableName, c.LineNumber)),
            "Embedded migrationBuilder.Sql() adds a NOT NULL column with a non-deterministic row-rewriting default.");
        Report(SMG026,
            parsed.DroppedObjects.Any(o => !parsed.WasObjectCreatedOrReplaced(o.ObjectKind, o.ObjectName)),
            "Embedded migrationBuilder.Sql() drops a view, procedure, or function without recreating it.");
        Report(SMG027,
            parsed.IndexRebuilds.Any(r => !r.HasOnlineOn && !parsed.WasTableCreatedEarlier(r.TableName, r.LineNumber)),
            "Embedded ALTER INDEX REBUILD omits WITH (ONLINE = ON).");
        Report(SMG029,
            parsed.AddForeignKeys.Any(f => f.HasCascadeDelete && !parsed.WasTableCreatedEarlier(f.TableName, f.LineNumber)),
            "Embedded migrationBuilder.Sql() adds a foreign key with ON DELETE CASCADE on an existing table.");

        var unbounded = parsed.Mutations.FirstOrDefault(m => !m.HasWhereClause);
        Report(SMG010, unbounded != null,
            $"Embedded migrationBuilder.Sql() executes an unbounded {unbounded?.Verb} without a WHERE clause.");
    }

    private static void CollectNonSequentialGuidsFromCreateTable(
        InvocationExpressionSyntax createTable,
        string normTableName,
        EfCoreColumnChange.Database database,
        Dictionary<string, string> constants,
        HashSet<string> nonSequentialGuids)
    {
        if (string.IsNullOrEmpty(normTableName)) return;
        var colsArg = GetArgument(createTable.ArgumentList.Arguments, "columns", 1);
        if (colsArg == null) return;

        foreach (var prop in colsArg.Expression.DescendantNodes().OfType<AnonymousObjectMemberDeclaratorSyntax>())
        {
            if (prop.Expression is not InvocationExpressionSyntax colCall || GetMethodName(colCall) != "Column")
                continue;

            var colArgs = colCall.ArgumentList.Arguments;
            var explicitName = GetStringArg(colArgs, "name", -1, constants);
            var colName = NormalizeId(explicitName ?? prop.NameEquals?.Name.Identifier.ValueText);
            if (string.IsNullOrEmpty(colName)) continue;

            var typeArg = GetStringArg(colArgs, "type", -1, constants);
            var defaultSql = GetStringArg(colArgs, "defaultValueSql", -1, constants);
            if (IsSqlServerGuidColumn(colCall, typeArg, database) && !ContainsNewSequentialId(defaultSql))
                nonSequentialGuids.Add(normTableName + "." + colName);
        }
    }

    private static bool IsSqlServerGuidColumn(
        InvocationExpressionSyntax columnCall,
        string? typeArg,
        EfCoreColumnChange.Database database)
    {
        if (typeArg != null && string.Equals(typeArg, "uniqueidentifier", StringComparison.OrdinalIgnoreCase))
            return true;

        if (database != EfCoreColumnChange.Database.SqlServer)
            return false;

        if (columnCall.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax { TypeArgumentList.Arguments.Count: 1 } generic })
        {
            var clr = generic.TypeArgumentList.Arguments[0].ToString().TrimEnd('?');
            return clr is "Guid" or "System.Guid";
        }
        return false;
    }

    private static bool ContainsNewSequentialId(string? defaultSql) =>
        defaultSql != null && defaultSql.IndexOf("NEWSEQUENTIALID", StringComparison.OrdinalIgnoreCase) >= 0;

    private static string? ExtractVolatileDefaultSql(string? defaultSql)
    {
        if (defaultSql == null || defaultSql.Length == 0) return null;
        if (defaultSql.IndexOf("NEWID", StringComparison.OrdinalIgnoreCase) >= 0) return "NEWID()";
        if (defaultSql.IndexOf("NEWSEQUENTIALID", StringComparison.OrdinalIgnoreCase) >= 0) return "NEWSEQUENTIALID()";
        if (defaultSql.IndexOf("RAND(", StringComparison.OrdinalIgnoreCase) >= 0) return "RAND()";
        return null;
    }

    private static bool IsCascadeReferentialAction(ArgumentSyntax? onDeleteArg)
    {
        if (onDeleteArg == null) return false;
        var text = onDeleteArg.Expression.ToString();
        return text.EndsWith(".Cascade", StringComparison.Ordinal) || text == "Cascade";
    }

    private static bool IsExplicitlyNonClustered(InvocationExpressionSyntax keyOrPk)
    {
        SyntaxNode node = keyOrPk;
        while (node.Parent is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Annotation" } member
            && member.Parent is InvocationExpressionSyntax annotation)
        {
            var annArgs = annotation.ArgumentList.Arguments;
            if (annArgs.Count >= 2
                && annArgs[0].Expression is LiteralExpressionSyntax nameLit
                && nameLit.Token.ValueText == "SqlServer:Clustered"
                && annArgs[1].Expression.IsKind(SyntaxKind.FalseLiteralExpression))
            {
                return true;
            }
            node = annotation;
        }
        return false;
    }

    private static bool IsExplicitlyClustered(InvocationExpressionSyntax createIndex)
    {
        SyntaxNode node = createIndex;
        while (node.Parent is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Annotation" } member
            && member.Parent is InvocationExpressionSyntax annotation)
        {
            var annArgs = annotation.ArgumentList.Arguments;
            if (annArgs.Count >= 2
                && annArgs[0].Expression is LiteralExpressionSyntax nameLit
                && nameLit.Token.ValueText == "SqlServer:Clustered"
                && annArgs[1].Expression.IsKind(SyntaxKind.TrueLiteralExpression))
            {
                return true;
            }
            node = annotation;
        }
        return false;
    }

    private static void ReportIfNotSuppressed(
        SyntaxNodeAnalysisContext context,
        DiagnosticDescriptor descriptor,
        SyntaxNode node,
        string[] lines,
        int lineNumber,
        string detail)
    {
        if (IsSuppressed(lines, lineNumber, descriptor.Id))
            return;

        context.ReportDiagnostic(Diagnostic.Create(descriptor, node.GetLocation(), detail));
    }

    private static bool IsSuppressed(string[] lines, int lineNumber, string ruleId)
    {
        for (var i = 0; i < Math.Min(5, lines.Length); i++)
        {
            if (lines[i].IndexOf("sqlguard-ignore-file", StringComparison.OrdinalIgnoreCase) >= 0
                && (lines[i].IndexOf(ruleId, StringComparison.OrdinalIgnoreCase) >= 0
                    || lines[i].IndexOf("all", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return true;
            }
        }

        for (var offset = -1; offset <= 0; offset++)
        {
            var idx = lineNumber - 1 + offset;
            if (idx < 0 || idx >= lines.Length) continue;
            if (lines[idx].IndexOf("sqlguard-ignore", StringComparison.OrdinalIgnoreCase) >= 0
                && (lines[idx].IndexOf(ruleId, StringComparison.OrdinalIgnoreCase) >= 0
                    || lines[idx].IndexOf("all", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return true;
            }
        }

        return false;
    }

    private static int GetLineNumber(SyntaxNode node) =>
        node.GetLocation().GetMappedLineSpan().StartLinePosition.Line + 1;

    private static string? GetMethodName(InvocationExpressionSyntax invocation) =>
        invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name switch
            {
                GenericNameSyntax generic => generic.Identifier.ValueText,
                SimpleNameSyntax simple => simple.Identifier.ValueText,
                _ => null
            },
            _ => null
        };

    private static Dictionary<string, string> CollectConstants(SyntaxNode root)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var decl in root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
        {
            if (decl.Initializer?.Value is { } expr && ExtractString(expr, map) is { } val)
                map[decl.Identifier.ValueText] = val;
        }
        return map;
    }

    // table.PrimaryKey("PK_Orders", x => x.Id) or x => new { x.OrderId, x.LineId }
    private static IEnumerable<string> GetKeyColumns(InvocationExpressionSyntax key) =>
        key.ArgumentList.Arguments
            .Select(a => a.Expression)
            .OfType<LambdaExpressionSyntax>()
            .SelectMany(l => l.Body.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>())
            .Select(m => m.Name.Identifier.ValueText);

    // Identity columns fill themselves in, and EF Core marks them with an annotation after the call.
    private static bool IsGeneratedByDatabase(InvocationExpressionSyntax addColumn)
    {
        SyntaxNode node = addColumn;
        while (node.Parent is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Annotation" or "OldAnnotation" } member
            && member.Parent is InvocationExpressionSyntax annotation)
        {
            var name = (annotation.ArgumentList.Arguments.FirstOrDefault()?.Expression as LiteralExpressionSyntax)?.Token.ValueText;
            if (name is not null && (name.EndsWith(":Identity", StringComparison.Ordinal)
                || name.EndsWith(":ValueGenerationStrategy", StringComparison.Ordinal)
                || name.EndsWith(":Autoincrement", StringComparison.Ordinal)))
            {
                return true;
            }
            node = annotation;
        }
        return false;
    }

    private static ArgumentSyntax? GetArgument(SeparatedSyntaxList<ArgumentSyntax> args, string name, int posFallback)
    {
        foreach (var a in args)
        {
            if (a.NameColon?.Name.Identifier.ValueText == name)
                return a;
        }
        if (posFallback >= 0 && posFallback < args.Count && args[posFallback].NameColon == null)
            return args[posFallback];
        return null;
    }

    private static bool HasNamed(SeparatedSyntaxList<ArgumentSyntax> args, string name) =>
        args.Any(a => a.NameColon?.Name.Identifier.ValueText == name);

    private static bool IsBoolFalse(SeparatedSyntaxList<ArgumentSyntax> args, string name)
    {
        var a = GetArgument(args, name, -1);
        return a?.Expression is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.FalseLiteralExpression);
    }

    private static string? GetStringArg(SeparatedSyntaxList<ArgumentSyntax> args, string name, int pos, Dictionary<string, string> constants) =>
        ExtractString(GetArgument(args, name, pos)?.Expression, constants);

    private static List<string> GetStringOrArrayArg(SeparatedSyntaxList<ArgumentSyntax> args, string single, string plural, Dictionary<string, string> constants)
    {
        var s = GetStringArg(args, single, 2, constants);
        if (s != null && s.Length > 0)
            return new List<string> { s };

        var p = GetArgument(args, plural, 2);
        var list = new List<string>();
        if (p == null) return list;

        foreach (var lit in p.Expression.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>())
        {
            if (lit.IsKind(SyntaxKind.StringLiteralExpression))
                list.Add(lit.Token.ValueText);
        }
        return list;
    }

    private static string? ExtractString(ExpressionSyntax? expr, Dictionary<string, string>? constants)
    {
        if (expr == null) return null;

        if (expr is LiteralExpressionSyntax lit
            && (lit.IsKind(SyntaxKind.StringLiteralExpression)
                || lit.Token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken)
                || lit.Token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken)))
        {
            return lit.Token.ValueText;
        }

        if (expr is IdentifierNameSyntax id && constants != null && constants.TryGetValue(id.Identifier.ValueText, out var val))
            return val;

        if (expr is InvocationExpressionSyntax inv
            && inv.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" }
            && inv.ArgumentList.Arguments.Count == 1)
        {
            var argExpr = inv.ArgumentList.Arguments[0].Expression;
            if (argExpr is IdentifierNameSyntax nameId) return nameId.Identifier.ValueText;
            if (argExpr is MemberAccessExpressionSyntax mem) return mem.Name.Identifier.ValueText;
        }

        if (expr is BinaryExpressionSyntax bin && bin.IsKind(SyntaxKind.AddExpression))
        {
            var l = ExtractString(bin.Left, constants);
            var r = ExtractString(bin.Right, constants);
            return l != null && r != null ? l + r : null;
        }

        if (expr is ParenthesizedExpressionSyntax paren)
            return ExtractString(paren.Expression, constants);

        return null;
    }

    private static string NormalizeId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var cleaned = raw!.Trim().Replace("[", "").Replace("]", "").Replace("\"", "").Replace("`", "");
        var dot = cleaned.LastIndexOf('.');
        return dot >= 0 && dot + 1 < cleaned.Length ? cleaned.Substring(dot + 1) : cleaned;
    }
}
