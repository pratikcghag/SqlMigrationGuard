using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SqlMigrationGuard.Core.Parsing;

/// <summary>
/// Recognises AlterColumn calls that only touch metadata, so table size does not matter,
/// and identifies deterministic column-narrowing changes (maxLength, precision/scale, or integer width reductions).
/// </summary>
internal static class EfCoreColumnChange
{
    internal enum Database
    {
        Unknown,
        SqlServer,
        PostgreSql,
        Other
    }

    private static readonly Regex SqlServerType = new(
        @"^(nvarchar|nchar)\(|^(uniqueidentifier|datetime2|datetimeoffset)\b", RegexOptions.CultureInvariant);

    private static readonly Regex PostgreSqlType = new(
        @"^(character varying|timestamp with(out)? time zone|jsonb|citext|bytea|double precision)\b", RegexOptions.CultureInvariant);

    private static readonly Regex OtherType = new(
        @"^(TEXT|INTEGER|REAL|BLOB|NVARCHAR2|NUMBER)\b|^(longtext|longblob|tinytext|mediumtext)\b|CHARACTER SET", RegexOptions.CultureInvariant);

    private static readonly Regex PostgreSqlVarchar = new(@"^(?:character varying|varchar)\((\d+)\)$", RegexOptions.CultureInvariant);

    /// <summary>EF Core writes the provider's own annotations and type names into the file. Mixed signs mean unknown.</summary>
    public static Database DetectDatabase(SyntaxNode root)
    {
        var found = Database.Unknown;
        foreach (var literal in root.DescendantNodes().OfType<LiteralExpressionSyntax>())
        {
            if (!literal.IsKind(SyntaxKind.StringLiteralExpression)) continue;
            var sign = Classify(literal);
            if (sign == Database.Unknown || sign == found) continue;
            if (found != Database.Unknown) return Database.Unknown;
            found = sign;
        }
        return found;
    }

    public static string DescribeNarrowing(string from, string to) =>
        $"It narrows the column from {from} to {to}, so check first that every existing value still fits.";

    /// <summary>Says what an AlterColumn call cuts off, or null when the new column is at least as large as the old one.</summary>
    public static string? FindNarrowing(InvocationExpressionSyntax alterColumn)
    {
        string? type = null, oldType = null;
        int? maxLength = null, oldMaxLength = null;
        int? precision = null, oldPrecision = null;
        int? scale = null, oldScale = null;
        string? oldClrType = null;

        foreach (var argument in alterColumn.ArgumentList.Arguments)
        {
            var value = argument.Expression;
            switch (argument.NameColon?.Name.Identifier.ValueText)
            {
                case "type": type = Text(value); break;
                case "oldType": oldType = Text(value); break;
                case "maxLength": maxLength = IntValue(value); break;
                case "oldMaxLength": oldMaxLength = IntValue(value); break;
                case "precision": precision = IntValue(value); break;
                case "oldPrecision": oldPrecision = IntValue(value); break;
                case "scale": scale = IntValue(value); break;
                case "oldScale": oldScale = IntValue(value); break;
                case "oldClrType" when value is TypeOfExpressionSyntax typeOfExpr:
                    oldClrType = typeOfExpr.Type.ToString();
                    break;
            }
        }

        // The column itself stays the same size, for example NVARCHAR(MAX) with a smaller length limit in the model.
        if (type is not null && string.Equals(type, oldType, StringComparison.OrdinalIgnoreCase)) return null;

        if (maxLength.HasValue && oldMaxLength.HasValue && maxLength.Value < oldMaxLength.Value)
            return DescribeNarrowing($"{oldMaxLength.Value}", $"{maxLength.Value}");

        if (precision.HasValue && oldPrecision.HasValue)
        {
            var newSc = scale ?? 0;
            var oldSc = oldScale ?? 0;
            if (precision.Value < oldPrecision.Value || newSc < oldSc || (precision.Value - newSc) < (oldPrecision.Value - oldSc))
                return DescribeNarrowing($"precision ({oldPrecision.Value},{oldSc})", $"({precision.Value},{newSc})");
        }

        var newSpec = ColumnTypeSpec.TryParse(type);
        var oldSpec = ColumnTypeSpec.TryParse(oldType);
        if (newSpec is not null && oldSpec is not null && newSpec.IsNarrowingFrom(oldSpec))
            return DescribeNarrowing($"'{oldSpec.DisplayName}'", $"'{newSpec.DisplayName}'");

        if (maxLength.HasValue && oldSpec is { Category: "string", MaxLength: int.MaxValue } && newSpec is null)
            return DescribeNarrowing($"'{oldSpec.DisplayName}'", $"{maxLength.Value}");

        var clrType = ExtractGenericTypeArg(alterColumn);
        return ClrNumericByteWidth(clrType) < ClrNumericByteWidth(oldClrType)
            ? DescribeNarrowing($"'{oldClrType}'", $"'{clrType}'")
            : null;
    }

    public static bool IsMetadataOnly(InvocationExpressionSyntax alterColumn, Database database)
    {
        if (database is not (Database.SqlServer or Database.PostgreSql)) return false;

        string? type = null, oldType = null, collation = null, oldCollation = null;
        bool? nullable = null;
        var oldNullable = false;
        foreach (var argument in alterColumn.ArgumentList.Arguments)
        {
            var value = argument.Expression;
            switch (argument.NameColon?.Name.Identifier.ValueText)
            {
                case "type": type = Text(value); break;
                case "oldType": oldType = Text(value); break;
                case "collation": collation = value.ToString(); break;
                case "oldCollation": oldCollation = value.ToString(); break;
                case "nullable" when value.IsKind(SyntaxKind.TrueLiteralExpression): nullable = true; break;
                case "nullable" when value.IsKind(SyntaxKind.FalseLiteralExpression): nullable = false; break;
                case "oldNullable": oldNullable = !value.IsKind(SyntaxKind.FalseLiteralExpression); break;
                case "computedColumnSql" or "oldComputedColumnSql" or "stored" or "oldStored" or "rowVersion" or "oldRowVersion":
                    return false;
            }
        }

        if (type is null || oldType is null || nullable is null || collation != oldCollation) return false;

        if (!AnnotationsMatch(alterColumn)) return false;
        var sameType = string.Equals(type, oldType, StringComparison.OrdinalIgnoreCase);

        // On SQL Server, allowing NULL rewrites every nonclustered index that holds the column, and EF Core
        // rebuilds indexes after any type change, even a wider NVARCHAR. This file cannot show whether such an
        // index exists, so only a change that keeps both, such as a new default, is certain to be quick.
        if (database == Database.SqlServer) return sameType && nullable == oldNullable;

        // Making a column required has to check every row.
        if (nullable == false && oldNullable) return false;
        return sameType || IsWiderPostgreSqlText(oldType, type);
    }

    private static Database Classify(LiteralExpressionSyntax literal)
    {
        var text = literal.Token.ValueText;
        if (text.StartsWith("SqlServer:", StringComparison.Ordinal)) return Database.SqlServer;
        if (text.StartsWith("Npgsql:", StringComparison.Ordinal)) return Database.PostgreSql;
        if (text.StartsWith("MySql:", StringComparison.Ordinal)
            || text.StartsWith("Sqlite:", StringComparison.Ordinal)
            || text.StartsWith("Oracle:", StringComparison.Ordinal)) return Database.Other;

        // Type names count only where a type is expected, because "TEXT" could be any other string.
        var isType = literal.Parent is ArgumentSyntax { NameColon.Name.Identifier.ValueText: "type" or "oldType" };
        if (!isType) return Database.Unknown;
        if (SqlServerType.IsMatch(text)) return Database.SqlServer;
        if (PostgreSqlType.IsMatch(text)) return Database.PostgreSql;
        return OtherType.IsMatch(text) ? Database.Other : Database.Unknown;
    }

    private static bool IsWiderPostgreSqlText(string oldType, string type)
    {
        var old = PostgreSqlVarchar.Match(oldType);
        if (!old.Success) return false;
        if (type is "text" or "character varying") return true;
        var now = PostgreSqlVarchar.Match(type);
        return now.Success
            && int.TryParse(old.Groups[1].Value, out var from)
            && int.TryParse(now.Groups[1].Value, out var to)
            && to >= from;
    }

    // .Annotation(...) describes the new column and .OldAnnotation(...) the old one, for example identity settings.
    private static bool AnnotationsMatch(InvocationExpressionSyntax alterColumn)
    {
        var added = new List<string>();
        var removed = new List<string>();
        SyntaxNode node = alterColumn;
        while (node.Parent is MemberAccessExpressionSyntax member && member.Parent is InvocationExpressionSyntax call)
        {
            var target = member.Name.Identifier.ValueText switch
            {
                "Annotation" => added,
                "OldAnnotation" => removed,
                _ => null
            };
            if (target is null) return false;
            target.Add(call.ArgumentList.ToString());
            node = call;
        }
        return added.OrderBy(a => a, StringComparer.Ordinal).SequenceEqual(removed.OrderBy(a => a, StringComparer.Ordinal));
    }

    private static string? Text(ExpressionSyntax value) =>
        value is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression) ? literal.Token.ValueText : null;

    private static int? IntValue(ExpressionSyntax value) =>
        value is LiteralExpressionSyntax literal
        && literal.IsKind(SyntaxKind.NumericLiteralExpression)
        && int.TryParse(literal.Token.ValueText, out var num)
            ? num
            : null;

    private static string? ExtractGenericTypeArg(InvocationExpressionSyntax invocation) =>
        invocation.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax { TypeArgumentList.Arguments.Count: 1 } generic }
            ? generic.TypeArgumentList.Arguments[0].ToString()
            : null;

    private static int? ClrNumericByteWidth(string? clrType) =>
        clrType?.TrimEnd('?') switch
        {
            "long" or "Int64" or "System.Int64" => 8,
            "int" or "Int32" or "System.Int32" => 4,
            "short" or "Int16" or "System.Int16" => 2,
            "byte" or "Byte" or "System.Byte" or "sbyte" or "SByte" or "System.SByte" => 1,
            _ => null
        };
}
