using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SqlMigrationGuard.Core.Parsing;

/// <summary>
/// Parses EF Core C# migrations using Roslyn's CSharpSyntaxTree.
/// Walks only Up(MigrationBuilder) invocations (ignoring Down() and comments),
/// tracks stateful schema context (tables, column types, and indexes created in the same migration),
/// resolves C# 11 raw string literals, interpolated constants, and local/field const strings,
/// and extracts raw SQL strings from migrationBuilder.Sql(...) into TSqlAstAnalyzer.
/// </summary>
public static class RoslynEfCoreAnalyzer
{
    public static ParsedMigration Parse(string csharpCode)
    {
        var parsed = new ParsedMigration { UsedAstParser = true };
        var tree = CSharpSyntaxTree.ParseText(csharpCode);
        var root = tree.GetRoot();

        // Collect const/readonly string declarations in the class/method so migrationBuilder.Sql(sqlConst) resolves cleanly.
        var constants = CollectStringConstants(root);

        var database = EfCoreColumnChange.DetectDatabase(root);

        // Prefer Up(MigrationBuilder ...) method body; fall back to full root for standalone snippets.
        SyntaxNode scope = root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .FirstOrDefault(m =>
                m.Identifier.ValueText == "Up"
                && m.ParameterList.Parameters.Any(p => p.Type?.ToString().Contains("MigrationBuilder", StringComparison.Ordinal) == true))
            ?? root;

        foreach (var invocation in scope.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var methodName = GetMethodName(invocation);
            if (string.IsNullOrEmpty(methodName))
                continue;

            var line = invocation.GetLocation().GetMappedLineSpan().StartLinePosition.Line + 1;
            var args = invocation.ArgumentList.Arguments;

            switch (methodName)
            {
                case "CreateTable":
                {
                    var tableName = GetStringArg(args, "name", 0, constants);
                    parsed.RecordCreatedTable(tableName, line);
                    parsed.RecordDdl(line);

                    InspectCreateTableColumns(invocation, tableName, database, constants, parsed);

                    var constraintsArg = GetArgument(args, "constraints", -1);
                    var keys = constraintsArg?.Expression.DescendantNodes()
                        .OfType<InvocationExpressionSyntax>()
                        .Where(inv => GetMethodName(inv) is "PrimaryKey" or "UniqueConstraint")
                        .ToList() ?? [];
                    foreach (var key in keys)
                    {
                        var keyCols = GetKeyColumns(key).ToList();
                        parsed.RecordKey(tableName, keyCols);
                        if (GetMethodName(key) == "PrimaryKey"
                            && !IsExplicitlyNonClustered(key)
                            && keyCols.Count > 0
                            && !string.IsNullOrEmpty(keyCols[0])
                            && parsed.IsNonSequentialGuidColumn(tableName, keyCols[0]))
                        {
                            var pkLine = key.GetLocation().GetMappedLineSpan().StartLinePosition.Line + 1;
                            parsed.ClusteredGuidKeys.Add(new ClusteredGuidKeyOp(tableName ?? string.Empty, keyCols[0]!, "PRIMARY KEY", pkLine));
                        }
                    }
                    var hasPk = keys.Any(inv => GetMethodName(inv) == "PrimaryKey");
                    parsed.CreateTables.Add(new CreateTableOp(tableName ?? string.Empty, hasPk, line));
                    break;
                }

                case "DropTable":
                {
                    var tableName = GetStringArg(args, "name", 0, constants) ?? string.Empty;
                    parsed.DropTables.Add(new DropTableOp(tableName, line));
                    parsed.RecordDdl(line);
                    break;
                }

                case "DropColumn":
                {
                    var colName = GetStringArg(args, "name", 0, constants);
                    var tableName = GetStringArg(args, "table", 1, constants);
                    parsed.DropColumns.Add(new DropColumnOp(tableName, colName, line));
                    parsed.RecordDdl(line);
                    break;
                }

                case "DropIndex":
                {
                    var indexName = GetStringArg(args, "name", 0, constants);
                    var tableName = GetStringArg(args, "table", 1, constants);
                    parsed.DropIndexes.Add(new DropIndexOp(indexName, tableName, IsOnlineOrConcurrent: false, line));
                    parsed.RecordDdl(line);
                    break;
                }

                case "AddColumn":
                {
                    var colName = GetStringArg(args, "name", 0, constants) ?? string.Empty;
                    var tableName = GetStringArg(args, "table", 1, constants) ?? string.Empty;
                    var isNotNull = IsBoolArgFalse(args, "nullable");
                    var defaultSql = GetStringArg(args, "defaultValueSql", -1, constants);
                    var hasDefault = HasNamedArg(args, "defaultValue")
                        || defaultSql is not null
                        || HasNamedArg(args, "computedColumnSql")
                        || IsGeneratedByDatabase(invocation);
                    var typeArg = GetStringArg(args, "type", -1, constants);
                    var isUnboundedMax = typeArg is not null
                        && (typeArg.Equals("nvarchar(max)", StringComparison.OrdinalIgnoreCase)
                            || typeArg.Equals("varchar(max)", StringComparison.OrdinalIgnoreCase));

                    var typeSpec = ColumnTypeSpec.TryParse(typeArg);
                    parsed.RecordColumnType(tableName, colName, typeSpec);

                    if (IsSqlServerGuidColumn(invocation, typeArg, database) && !ContainsNewSequentialId(defaultSql))
                        parsed.RecordNonSequentialGuidColumn(tableName, colName);

                    var volatileDefault = isNotNull ? ExtractVolatileDefaultSql(defaultSql) : null;

                    parsed.AddColumns.Add(new AddColumnOp(tableName, colName, isNotNull, hasDefault, isUnboundedMax, line, VolatileDefaultFunction: volatileDefault, TypeSpec: typeSpec));
                    parsed.RecordDdl(line);
                    break;
                }

                case "AlterColumn":
                {
                    var colName = GetStringArg(args, "name", 0, constants);
                    var tableName = GetStringArg(args, "table", 1, constants);
                    var typeArg = GetStringArg(args, "type", -1, constants);
                    var newSpec = ColumnTypeSpec.TryParse(typeArg);
                    var hasNarrowing = EfCoreColumnChange.TryDescribeNarrowing(invocation, out var narrowingDetail);

                    if (!EfCoreColumnChange.IsMetadataOnly(invocation, database) || hasNarrowing)
                    {
                        parsed.AlterColumns.Add(new AlterColumnOp(
                            tableName,
                            colName,
                            line,
                            NewTypeSpec: newSpec,
                            ExplicitNarrowingDetail: hasNarrowing ? narrowingDetail : null));
                    }
                    parsed.RecordDdl(line);
                    break;
                }

                case "CreateIndex":
                {
                    var indexName = GetStringArg(args, "name", 0, constants);
                    var tableName = GetStringArg(args, "table", 1, constants);
                    var cols = GetStringOrStringArrayArg(args, "column", "columns", constants);
                    foreach (var c in cols)
                        parsed.RecordIndexedColumn(tableName, c);

                    if (IsExplicitlyClustered(invocation) && cols.Count > 0 && parsed.IsNonSequentialGuidColumn(tableName, cols[0]))
                    {
                        var idxLabel = string.IsNullOrEmpty(indexName) ? "CLUSTERED INDEX" : $"CLUSTERED INDEX '{indexName}'";
                        parsed.ClusteredGuidKeys.Add(new ClusteredGuidKeyOp(tableName ?? string.Empty, cols[0], idxLabel, line));
                    }

                    parsed.CreateIndexes.Add(new CreateIndexOp(indexName, tableName, cols, HasOnlineOn: false, HasConcurrently: false, IsTSqlSyntax: false, line));
                    parsed.RecordDdl(line);
                    break;
                }

                case "AddForeignKey":
                {
                    var tableName = GetStringArg(args, "table", 1, constants);
                    var cols = GetStringOrStringArrayArg(args, "column", "columns", constants);
                    var hasCascade = IsCascadeReferentialAction(GetArgument(args, "onDelete", -1));
                    parsed.AddForeignKeys.Add(new AddForeignKeyOp(tableName, cols, line, HasCascadeDelete: hasCascade));
                    parsed.RecordDdl(line);
                    break;
                }

                case "AddPrimaryKey":
                {
                    var tableName = GetStringArg(args, "table", 1, constants);
                    var cols = GetStringOrStringArrayArg(args, "column", "columns", constants);
                    parsed.RecordKey(tableName, cols);
                    if (!IsExplicitlyNonClustered(invocation) && cols.Count > 0 && parsed.IsNonSequentialGuidColumn(tableName, cols[0]))
                        parsed.ClusteredGuidKeys.Add(new ClusteredGuidKeyOp(tableName ?? string.Empty, cols[0], "PRIMARY KEY", line));
                    break;
                }

                case "AddUniqueConstraint":
                    parsed.RecordKey(GetStringArg(args, "table", 1, constants), GetStringOrStringArrayArg(args, "column", "columns", constants));
                    break;

                case "RenameTable":
                case "RenameColumn":
                {
                    var target = GetStringArg(args, "name", 0, constants);
                    parsed.Renames.Add(new RenameOp(methodName, target, line));
                    parsed.RecordDdl(line);
                    break;
                }

                case "Sql":
                {
                    var sqlArg = GetArgument(args, "sql", 0);
                    var rawSql = TryExtractConstantString(sqlArg?.Expression, constants);
                    if (!string.IsNullOrWhiteSpace(rawSql))
                    {
                        var sqlLine = sqlArg!.GetLocation().GetMappedLineSpan().StartLinePosition.Line + 1;
                        var embedded = TSqlAstAnalyzer.Parse(rawSql);
                        parsed.MergeFromEmbeddedSql(embedded, sqlLine);
                    }
                    break;
                }
            }
        }

        return parsed;
    }

    private static void InspectCreateTableColumns(
        InvocationExpressionSyntax createTable,
        string? tableName,
        EfCoreColumnChange.Database database,
        IReadOnlyDictionary<string, string> constants,
        ParsedMigration parsed)
    {
        var colsArg = GetArgument(createTable.ArgumentList.Arguments, "columns", 1);
        if (colsArg is null) return;

        foreach (var prop in colsArg.Expression.DescendantNodes().OfType<AnonymousObjectMemberDeclaratorSyntax>())
        {
            if (prop.Expression is not InvocationExpressionSyntax colCall || GetMethodName(colCall) != "Column")
                continue;

            var colArgs = colCall.ArgumentList.Arguments;
            var explicitName = GetStringArg(colArgs, "name", -1, constants);
            var colName = explicitName
                ?? prop.NameEquals?.Name.Identifier.ValueText
                ?? string.Empty;
            if (string.IsNullOrEmpty(colName)) continue;

            var typeArg = GetStringArg(colArgs, "type", -1, constants);
            parsed.RecordColumnType(tableName, colName, ColumnTypeSpec.TryParse(typeArg));

            var defaultSql = GetStringArg(colArgs, "defaultValueSql", -1, constants);
            if (IsSqlServerGuidColumn(colCall, typeArg, database) && !ContainsNewSequentialId(defaultSql))
                parsed.RecordNonSequentialGuidColumn(tableName, colName);
        }
    }

    private static bool IsSqlServerGuidColumn(
        InvocationExpressionSyntax columnCall,
        string? typeArg,
        EfCoreColumnChange.Database database)
    {
        if (typeArg is not null && typeArg.Equals("uniqueidentifier", StringComparison.OrdinalIgnoreCase))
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
        defaultSql is not null && defaultSql.Contains("NEWSEQUENTIALID", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractVolatileDefaultSql(string? defaultSql)
    {
        if (string.IsNullOrWhiteSpace(defaultSql)) return null;
        if (defaultSql.Contains("NEWID", StringComparison.OrdinalIgnoreCase)) return "NEWID()";
        if (defaultSql.Contains("NEWSEQUENTIALID", StringComparison.OrdinalIgnoreCase)) return "NEWSEQUENTIALID()";
        if (defaultSql.Contains("RAND(", StringComparison.OrdinalIgnoreCase)) return "RAND()";
        return null;
    }

    private static bool IsCascadeReferentialAction(ArgumentSyntax? onDeleteArg)
    {
        if (onDeleteArg is null) return false;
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

    private static Dictionary<string, string> CollectStringConstants(SyntaxNode root)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var declarator in root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
        {
            if (declarator.Initializer?.Value is { } initExpr
                && TryExtractConstantString(initExpr, map) is { } val)
            {
                map[declarator.Identifier.ValueText] = val;
            }
        }

        return map;
    }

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

    // table.PrimaryKey("PK_Orders", x => x.Id) or x => new { x.OrderId, x.LineId }
    private static IEnumerable<string?> GetKeyColumns(InvocationExpressionSyntax key) =>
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

    private static ArgumentSyntax? GetArgument(SeparatedSyntaxList<ArgumentSyntax> args, string name, int positionalFallback)
    {
        foreach (var arg in args)
        {
            if (arg.NameColon?.Name.Identifier.ValueText == name)
                return arg;
        }

        if (positionalFallback >= 0 && positionalFallback < args.Count && args[positionalFallback].NameColon is null)
            return args[positionalFallback];

        return null;
    }

    private static bool HasNamedArg(SeparatedSyntaxList<ArgumentSyntax> args, string name) =>
        args.Any(a => a.NameColon?.Name.Identifier.ValueText == name);

    private static bool IsBoolArgFalse(SeparatedSyntaxList<ArgumentSyntax> args, string name)
    {
        var arg = GetArgument(args, name, -1);
        return arg?.Expression is LiteralExpressionSyntax literal
            && literal.IsKind(SyntaxKind.FalseLiteralExpression);
    }

    private static string? GetStringArg(
        SeparatedSyntaxList<ArgumentSyntax> args,
        string name,
        int positionalFallback,
        IReadOnlyDictionary<string, string> constants)
    {
        var arg = GetArgument(args, name, positionalFallback);
        return TryExtractConstantString(arg?.Expression, constants);
    }

    private static IReadOnlyList<string> GetStringOrStringArrayArg(
        SeparatedSyntaxList<ArgumentSyntax> args,
        string singleName,
        string pluralName,
        IReadOnlyDictionary<string, string> constants)
    {
        var single = GetStringArg(args, singleName, 2, constants);
        if (!string.IsNullOrEmpty(single))
            return [single];

        var pluralArg = GetArgument(args, pluralName, 2);
        if (pluralArg is null) return [];

        var results = new List<string>();
        foreach (var literal in pluralArg.Expression.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>())
        {
            if (literal.IsKind(SyntaxKind.StringLiteralExpression) || literal.IsKind(SyntaxKind.Utf8StringLiteralExpression))
                results.Add(literal.Token.ValueText);
        }
        return results;
    }

    private static string? TryExtractConstantString(
        ExpressionSyntax? expression,
        IReadOnlyDictionary<string, string>? constants = null)
    {
        if (expression is null) return null;

        return expression switch
        {
            // Classic "...", verbatim @"...", single-line/multi-line raw """...""", and UTF-8 string literals
            LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression)
                || lit.IsKind(SyntaxKind.Utf8StringLiteralExpression)
                || lit.Token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken)
                || lit.Token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken) => lit.Token.ValueText,

            // Interpolated strings ($"..." or $"""..."""): resolve known constants or preserve safe identifier placeholders
            InterpolatedStringExpressionSyntax interp => ExtractInterpolatedString(interp, constants),

            // Identifier referencing a const/local string variable (e.g. const string sql = """..."""; migrationBuilder.Sql(sql);)
            IdentifierNameSyntax id when constants is not null && constants.TryGetValue(id.Identifier.ValueText, out var val) => val,

            // nameof(Orders) -> "Orders"
            InvocationExpressionSyntax inv when inv.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" }
                && inv.ArgumentList.Arguments.Count == 1 => ExtractNameOf(inv.ArgumentList.Arguments[0].Expression),

            BinaryExpressionSyntax bin when bin.IsKind(SyntaxKind.AddExpression) =>
                TryExtractConstantString(bin.Left, constants) is { } left && TryExtractConstantString(bin.Right, constants) is { } right
                    ? left + right
                    : null,

            ParenthesizedExpressionSyntax paren => TryExtractConstantString(paren.Expression, constants),
            _ => null
        };
    }

    private static string ExtractInterpolatedString(
        InterpolatedStringExpressionSyntax interp,
        IReadOnlyDictionary<string, string>? constants)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var part in interp.Contents)
        {
            switch (part)
            {
                case InterpolatedStringTextSyntax text:
                    sb.Append(text.TextToken.ValueText);
                    break;
                case InterpolationSyntax hole:
                    var resolved = TryExtractConstantString(hole.Expression, constants)
                        ?? ExtractNameOf(hole.Expression)
                        ?? "InterpolatedIdentifier";
                    sb.Append(resolved);
                    break;
            }
        }
        return sb.ToString();
    }

    private static string? ExtractNameOf(ExpressionSyntax expr) =>
        expr switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax mem => mem.Name.Identifier.ValueText,
            _ => null
        };
}
