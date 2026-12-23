namespace SqlMigrationGuard.Core.Parsing;

/// <summary>
/// Reads the statements ScriptDom cannot, which in practice means PostgreSQL syntax such as
/// ADD COLUMN, CASCADE, CONCURRENTLY, DO $EF$ idempotent blocks, VACUUM FULL, REFRESH MATERIALIZED VIEW,
/// REINDEX, and :: casts. Also extracts EF Core __EFMigrationsHistory block spans across dialects.
/// </summary>
internal static class SqlStatementScanner
{
    private static readonly HashSet<string> AlterTableVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "ADD", "ALTER", "DROP", "RENAME", "SET", "RESET", "OWNER", "ENABLE", "DISABLE",
        "VALIDATE", "ATTACH", "DETACH", "INHERIT", "NO", "CLUSTER", "REPLICA", "FORCE"
    };

    private static readonly HashSet<string> ColumnConstraintKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "NOT", "NULL", "DEFAULT", "CONSTRAINT", "PRIMARY", "UNIQUE", "REFERENCES", "CHECK",
        "GENERATED", "IDENTITY", "COLLATE", "AS"
    };

    /// <summary>Extracts EF Core --idempotent and bundled __EFMigrationsHistory migration spans with exact line numbers.</summary>
    public static void PopulateEfMigrationBlocks(ParsedMigration parsed, string sql)
    {
        if (sql.IndexOf("__EFMigrationsHistory", StringComparison.OrdinalIgnoreCase) < 0)
            return;

        var tokens = UnwrapDoBlocks(SqlTokenizer.Tokenize(sql));
        if (tokens.Count == 0)
            return;

        var lastFileLine = tokens[tokens.Count - 1].Line;
        var ifBlocks = new List<(string MigrationId, int StartLine, int TokenIndex)>();

        for (var i = 0; i + 5 < tokens.Count; i++)
        {
            if (!tokens[i].IsWord("IF") || !tokens[i + 1].IsWord("NOT") || !tokens[i + 2].IsWord("EXISTS") || !tokens[i + 3].IsSymbol('('))
                continue;

            var parenDepth = tokens[i + 3].Depth;
            var j = i + 4;
            var mentionsHistory = false;
            string? migrationId = null;

            while (j < tokens.Count && !(tokens[j].IsSymbol(')') && tokens[j].Depth == parenDepth))
            {
                if (tokens[j].IsName && string.Equals(ParsedMigration.NormalizeIdentifier(tokens[j].Text), "__EFMigrationsHistory", StringComparison.OrdinalIgnoreCase))
                    mentionsHistory = true;

                if (tokens[j].IsName
                    && string.Equals(ParsedMigration.NormalizeIdentifier(tokens[j].Text), "MigrationId", StringComparison.OrdinalIgnoreCase)
                    && j + 2 < tokens.Count
                    && tokens[j + 1].IsSymbol('=')
                    && tokens[j + 2].Kind == SqlTokenKind.String
                    && !string.IsNullOrWhiteSpace(tokens[j + 2].Text))
                {
                    migrationId = tokens[j + 2].Text.Trim();
                }
                j++;
            }

            if (mentionsHistory && !string.IsNullOrEmpty(migrationId))
            {
                ifBlocks.Add((migrationId!, tokens[i].Line, i));
                i = j;
            }
        }

        if (ifBlocks.Count > 0)
        {
            for (var b = 0; b < ifBlocks.Count; b++)
            {
                var (migId, startLine, startIdx) = ifBlocks[b];
                var nextStartIdx = b + 1 < ifBlocks.Count ? ifBlocks[b + 1].TokenIndex : tokens.Count;
                var maxEndLine = b + 1 < ifBlocks.Count ? Math.Max(startLine, ifBlocks[b + 1].StartLine - 1) : lastFileLine;
                var endLine = FindHistoryInsertEndLine(tokens, startIdx, nextStartIdx, migId) ?? maxEndLine;

                parsed.MigrationBlocks.Add(new MigrationBlockSpan(migId, startLine, Math.Max(startLine, Math.Min(endLine, maxEndLine))));
            }
            return;
        }

        // Non-idempotent bundled EF Core script: each migration ends with INSERT INTO [__EFMigrationsHistory] VALUES ('<id>', ...).
        var blockStartLine = 1;
        for (var i = 0; i + 4 < tokens.Count; i++)
        {
            if (!tokens[i].IsWord("INSERT") || !tokens[i + 1].IsWord("INTO"))
                continue;

            var k = i + 2;
            var mentionsHistory = false;
            while (k < tokens.Count && !tokens[k].IsSymbol(';'))
            {
                if (tokens[k].IsName && string.Equals(ParsedMigration.NormalizeIdentifier(tokens[k].Text), "__EFMigrationsHistory", StringComparison.OrdinalIgnoreCase))
                {
                    mentionsHistory = true;
                    break;
                }
                k++;
            }

            if (!mentionsHistory)
                continue;

            string? migId = null;
            var stmtEnd = k;
            while (stmtEnd < tokens.Count && !tokens[stmtEnd].IsSymbol(';') && !IsBatchSeparator(tokens, stmtEnd))
            {
                if (migId is null && tokens[stmtEnd].IsWord("VALUES") && stmtEnd + 2 < tokens.Count && tokens[stmtEnd + 1].IsSymbol('(') && tokens[stmtEnd + 2].Kind == SqlTokenKind.String)
                {
                    migId = tokens[stmtEnd + 2].Text.Trim();
                }
                stmtEnd++;
            }

            var endLine = stmtEnd < tokens.Count ? tokens[stmtEnd].Line : lastFileLine;
            if (!string.IsNullOrEmpty(migId))
            {
                parsed.MigrationBlocks.Add(new MigrationBlockSpan(migId!, blockStartLine, Math.Max(blockStartLine, endLine)));
                blockStartLine = endLine + 1;
            }
            i = stmtEnd;
        }
    }

    private static int? FindHistoryInsertEndLine(List<SqlToken> tokens, int startIdx, int limitIdx, string migrationId)
    {
        for (var i = startIdx; i < limitIdx; i++)
        {
            if (!tokens[i].IsWord("INSERT")) continue;
            var hasHistory = false;
            var hasId = false;
            var j = i + 1;
            while (j < limitIdx && !tokens[j].IsSymbol(';'))
            {
                if (tokens[j].IsName && string.Equals(ParsedMigration.NormalizeIdentifier(tokens[j].Text), "__EFMigrationsHistory", StringComparison.OrdinalIgnoreCase))
                    hasHistory = true;
                if (tokens[j].Kind == SqlTokenKind.String && string.Equals(tokens[j].Text.Trim(), migrationId, StringComparison.OrdinalIgnoreCase))
                    hasId = true;
                j++;
            }

            if (hasHistory && hasId)
            {
                var endLine = j < limitIdx ? tokens[j].Line : tokens[limitIdx - 1].Line;
                // Step past trailing END IF; / END; / COMMIT; / GO belonging to this migration wrapper.
                var tail = j + 1;
                while (tail < limitIdx && (tokens[tail].IsWord("END") || tokens[tail].IsWord("IF") || tokens[tail].IsWord("COMMIT") || tokens[tail].IsWord("TRANSACTION") || tokens[tail].IsWord("GO") || tokens[tail].IsSymbol(';')))
                {
                    endLine = tokens[tail].Line;
                    tail++;
                }
                return endLine;
            }
        }
        return null;
    }

    /// <summary>Adds operations to <paramref name="parsed"/> that ScriptDom did not already find on the same line.</summary>
    public static void Supplement(ParsedMigration parsed, string sql, ISet<string> temporaryTables)
    {
        var found = new ParsedMigration();
        var rawTokens = UnwrapDoBlocks(SqlTokenizer.Tokenize(sql));
        var cleanedTokens = RemoveRoutineBodies(rawTokens, found);
        foreach (var statement in SplitStatements(cleanedTokens))
            Classify(new Cursor(statement), found, temporaryTables);

        parsed.MergeMissingFrom(found);
    }

    // PostgreSQL DO $EF$ ... $EF$; and DO $$ ... $$; execute their dollar-quoted block immediately during the migration.
    private static List<SqlToken> UnwrapDoBlocks(List<SqlToken> tokens)
    {
        if (!tokens.Any(t => t.IsWord("DO")))
            return tokens;

        var expanded = new List<SqlToken>(tokens.Count + 16);
        for (var i = 0; i < tokens.Count; i++)
        {
            if (!tokens[i].IsWord("DO"))
            {
                expanded.Add(tokens[i]);
                continue;
            }

            var j = i + 1;
            if (j + 1 < tokens.Count && tokens[j].IsWord("LANGUAGE"))
                j += 2;

            if (j < tokens.Count && tokens[j].Kind == SqlTokenKind.String && tokens[j].IsDollarQuoted)
            {
                var innerTokens = SqlTokenizer.Tokenize(tokens[j].Text, initialLine: tokens[j].Line);
                for (var k = 0; k < innerTokens.Count; k++)
                {
                    var inner = innerTokens[k];
                    var nextInner = k + 1 < innerTokens.Count ? innerTokens[k + 1] : null;

                    // PL/pgSQL BEGIN (as a block opener, not BEGIN TRANSACTION) and THEN open nested statement lists.
                    var isBlockBegin = inner.IsWord("BEGIN")
                        && nextInner is not null
                        && !nextInner.IsSymbol(';')
                        && !nextInner.IsWord("TRANSACTION")
                        && !nextInner.IsWord("TRAN")
                        && !nextInner.IsWord("WORK");

                    if (isBlockBegin || inner.IsWord("THEN") || inner.IsWord("ELSE"))
                    {
                        expanded.Add(inner);
                        expanded.Add(new SqlToken(SqlTokenKind.Symbol, ";", inner.Line, inner.Depth, false));
                    }
                    else
                    {
                        expanded.Add(inner);
                    }
                }

                i = j;
                if (i + 1 < tokens.Count && tokens[i + 1].IsWord("LANGUAGE"))
                    i += 2;
            }
            else
            {
                expanded.Add(tokens[i]);
            }
        }

        return expanded;
    }

    // Defining a procedure, function or trigger does not run the statements inside it, unless the same
    // script goes on to call it.
    private static List<SqlToken> RemoveRoutineBodies(List<SqlToken> tokens, ParsedMigration found)
    {
        var routines = new List<(int Start, int End, string Kind, string? Name)>();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (!StartsRoutine(tokens, i, out var routineKind, out var nameIndex)) continue;
            var end = FindRoutineEnd(tokens, i);
            var routineName = ReadNameAt(tokens, nameIndex);
            if (!string.IsNullOrEmpty(routineKind))
                found.RecordCreatedObject(routineKind, routineName);
            routines.Add((i, end, routineKind, routineName));
            i = end;
        }
        if (routines.Count == 0) return tokens;

        var called = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < tokens.Count; i++)
        {
            // MySQL scripts have no batch separator, so a CALL can look like part of the body before it.
            var isCall = tokens[i].IsWord("CALL")
                || ((tokens[i].IsWord("EXEC") || tokens[i].IsWord("EXECUTE")) && !routines.Any(r => i >= r.Start && i <= r.End));
            if (isCall && ReadNameAt(tokens, i + 1) is { } name) called.Add(name);
        }

        var kept = new List<SqlToken>();
        var position = 0;
        foreach (var (start, end, _, name) in routines)
        {
            kept.AddRange(tokens.GetRange(position, start - position));
            position = Math.Min(end + 1, tokens.Count);
            if (name is null || !called.Contains(name)) continue;

            var body = tokens.FindIndex(start, position - start, t => t.IsWord("BEGIN") || t.IsWord("AS"));
            if (body < 0) continue;
            if (body + 1 < position && tokens[body].IsWord("AS") && tokens[body + 1].IsWord("BEGIN")) body++;
            kept.Add(new SqlToken(SqlTokenKind.Symbol, ";", tokens[body].Line, 0, false));
            kept.AddRange(tokens.GetRange(body + 1, position - body - 1));
        }
        kept.AddRange(tokens.GetRange(position, tokens.Count - position));
        return kept;
    }

    // PostgreSQL keeps the body in one quoted string, so the definition ends at the next semicolon.
    // T-SQL bodies contain semicolons of their own and run to the end of the batch.
    private static int FindRoutineEnd(List<SqlToken> tokens, int start)
    {
        var end = tokens.FindIndex(start, t => t.IsSymbol(';'));
        if (end < 0) end = tokens.Count - 1;
        var definition = new Cursor(tokens.GetRange(start, end - start + 1));
        if (definition.Contains("LANGUAGE") || definition.Contains("EXECUTE", "FUNCTION") || definition.Contains("EXECUTE", "PROCEDURE"))
            return end;

        for (var i = start; i < tokens.Count; i++)
        {
            if (IsBatchSeparator(tokens, i)) return i;
        }
        return tokens.Count - 1;
    }

    private static string? ReadNameAt(List<SqlToken> tokens, int index) =>
        index < tokens.Count ? new Cursor(tokens.GetRange(index, Math.Min(5, tokens.Count - index))).ReadName() : null;

    private static bool StartsRoutine(List<SqlToken> tokens, int index, out string routineKind, out int nameIndex)
    {
        routineKind = string.Empty;
        nameIndex = -1;
        if (!tokens[index].IsWord("CREATE") && !tokens[index].IsWord("ALTER")) return false;
        var next = index + 1;
        if (next + 1 < tokens.Count && tokens[next].IsWord("OR") && (tokens[next + 1].IsWord("REPLACE") || tokens[next + 1].IsWord("ALTER"))) next += 2;
        if (next < tokens.Count && tokens[next].IsWord("CONSTRAINT")) next++;
        if (next >= tokens.Count) return false;

        nameIndex = next + 1;
        if (tokens[next].IsWord("PROCEDURE") || tokens[next].IsWord("PROC"))
        {
            routineKind = "PROCEDURE";
            return true;
        }
        if (tokens[next].IsWord("FUNCTION"))
        {
            routineKind = "FUNCTION";
            return true;
        }
        if (tokens[next].IsWord("TRIGGER"))
        {
            routineKind = "TRIGGER";
            return true;
        }
        return false;
    }

    private static bool IsBatchSeparator(List<SqlToken> tokens, int index) =>
        tokens[index].StartsLine && tokens[index].IsWord("GO") && (index + 1 == tokens.Count || tokens[index + 1].StartsLine);

    private static IEnumerable<List<SqlToken>> SplitStatements(List<SqlToken> tokens)
    {
        var current = new List<SqlToken>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var next = i + 1 < tokens.Count ? tokens[i + 1] : null;
            var isGo = IsBatchSeparator(tokens, i);

            if (token.IsSymbol(';') || isGo || StartsUnterminatedStatement(token, next))
            {
                if (current.Count > 0) yield return current;
                current = new List<SqlToken>();
                if (token.IsSymbol(';') || isGo) continue;
            }
            current.Add(token);
        }
        if (current.Count > 0) yield return current;
    }

    // T-SQL scripts often leave out semicolons, so DDL at the start of a line also begins a new statement.
    private static bool StartsUnterminatedStatement(SqlToken token, SqlToken? next)
    {
        if (!token.StartsLine || token.Depth > 0 || next is null) return false;
        if (token.IsWord("TRUNCATE")) return next.IsWord("TABLE");
        if (token.IsWord("REFRESH")) return next.IsWord("MATERIALIZED");
        if (!token.IsWord("CREATE") && !token.IsWord("ALTER") && !token.IsWord("DROP")) return false;
        return next.IsWord("TABLE") || next.IsWord("INDEX") || next.IsWord("VIEW") || next.IsWord("UNIQUE")
            || next.IsWord("CLUSTERED") || next.IsWord("NONCLUSTERED") || next.IsWord("MATERIALIZED")
            || next.IsWord("PROCEDURE") || next.IsWord("PROC") || next.IsWord("FUNCTION");
    }

    private static void Classify(Cursor cursor, ParsedMigration found, ISet<string> temporaryTables)
    {
        var line = cursor.Line;
        if (cursor.Accept("CREATE")) ReadCreate(cursor, found, line, temporaryTables);
        else if (cursor.Accept("DROP")) ReadDrop(cursor, found, line);
        else if (cursor.Accept("ALTER")) ReadAlter(cursor, found, line);
        else if (cursor.Accept("TRUNCATE")) ReadTruncate(cursor, found, line);
        else if (cursor.Accept("SET")) ReadSet(cursor, found);
        else if (cursor.Accept("VACUUM")) ReadVacuum(cursor, found, line);
        else if (cursor.Accept("CLUSTER")) ReadCluster(cursor, found, line);
        else if (cursor.Accept("REFRESH")) ReadRefresh(cursor, found, line);
        else if (cursor.Accept("REINDEX")) ReadReindex(cursor, found, line);
        else ReadDataChange(cursor, found);
    }

    private static void ReadCreate(Cursor cursor, ParsedMigration found, int line, ISet<string> temporaryTables)
    {
        if (cursor.Accept("OR") && !cursor.Accept("REPLACE")) cursor.Accept("ALTER");
        cursor.Accept("GLOBAL");
        cursor.Accept("LOCAL");
        var isTemporary = cursor.Accept("TEMP") || cursor.Accept("TEMPORARY");
        cursor.Accept("UNLOGGED");
        var isMaterialized = cursor.Accept("MATERIALIZED");
        cursor.Accept("RECURSIVE");
        cursor.Accept("UNIQUE");
        var isClusteredExplicit = cursor.Accept("CLUSTERED") || cursor.Accept("NONCLUSTERED");

        if (cursor.Accept("TABLE"))
        {
            cursor.Accept("IF", "NOT", "EXISTS");
            var table = cursor.ReadName() ?? string.Empty;
            if (isTemporary)
            {
                temporaryTables.Add(ParsedMigration.NormalizeIdentifier(table));
                return;
            }

            // Partitions and LIKE copies take their keys from another table.
            var hasPrimaryKey = cursor.Contains("PRIMARY", "KEY") || cursor.Contains("PARTITION", "OF") || cursor.Contains("LIKE");
            found.CreateTables.Add(new CreateTableOp(table, hasPrimaryKey, line));
            found.RecordCreatedTable(table, line);
            found.RecordDdl(line);
            found.RecordKey(table, cursor.ReadColumnListAfter("PRIMARY", "KEY"));
            cursor.RecordCreateTableColumnTypes(table, found);
        }
        else if (cursor.Accept("INDEX"))
        {
            var concurrently = cursor.Accept("CONCURRENTLY");
            var isPostgreSqlSyntax = cursor.Accept("IF", "NOT", "EXISTS") || concurrently;
            var index = cursor.Peek("ON") ? null : cursor.ReadName();
            cursor.Accept("ON");
            cursor.Accept("ONLY");
            var table = cursor.ReadName();
            if (cursor.Accept("USING"))
            {
                isPostgreSqlSyntax = true;
                cursor.ReadName();
            }
            var columns = cursor.ReadColumnList();
            foreach (var column in columns) found.RecordIndexedColumn(table, column);

            var online = cursor.Contains("ONLINE", "=", "ON");
            var dropExisting = cursor.Contains("DROP_EXISTING", "=", "ON");
            found.CreateIndexes.Add(new CreateIndexOp(index, table, columns, online, concurrently, isClusteredExplicit, line, IsPostgreSqlSyntax: isPostgreSqlSyntax, ReplacesExisting: dropExisting));
            found.RecordDdl(line);
        }
        else if (cursor.Accept("VIEW"))
        {
            cursor.Accept("IF", "NOT", "EXISTS");
            var viewName = cursor.ReadName();
            found.RecordCreatedObject(isMaterialized ? "MATERIALIZED VIEW" : "VIEW", viewName);
            found.RecordCreatedObject("VIEW", viewName);
            found.RecordDdl(line);
            if (cursor.SelectsStar()) found.SelectStars.Add(new SelectStarOp("CREATE VIEW", line));
        }
    }

    private static void ReadDrop(Cursor cursor, ParsedMigration found, int line)
    {
        var isMaterialized = cursor.Accept("MATERIALIZED");
        if (!isMaterialized && cursor.Accept("TABLE"))
        {
            cursor.Accept("IF", "EXISTS");
            foreach (var table in cursor.ReadNameList())
                found.DropTables.Add(new DropTableOp(table, line));
            found.RecordDdl(line);
        }
        else if (!isMaterialized && cursor.Accept("INDEX"))
        {
            var concurrently = cursor.Accept("CONCURRENTLY");
            cursor.Accept("IF", "EXISTS");
            var index = cursor.ReadName();
            var table = cursor.Accept("ON") ? cursor.ReadName() : null;
            var online = concurrently || cursor.Contains("ONLINE", "=", "ON");
            found.DropIndexes.Add(new DropIndexOp(index, table, online, line));
            found.RecordDdl(line);
        }
        else if (cursor.Accept("VIEW"))
        {
            cursor.Accept("IF", "EXISTS");
            foreach (var view in cursor.ReadNameList())
                found.DroppedObjects.Add(new DropObjectOp(isMaterialized ? "MATERIALIZED VIEW" : "VIEW", view, line));
            found.RecordDdl(line);
        }
        else if (!isMaterialized && (cursor.Accept("PROCEDURE") || cursor.Accept("PROC")))
        {
            cursor.Accept("IF", "EXISTS");
            foreach (var proc in cursor.ReadNameList())
                found.DroppedObjects.Add(new DropObjectOp("PROCEDURE", proc, line));
            found.RecordDdl(line);
        }
        else if (!isMaterialized && cursor.Accept("FUNCTION"))
        {
            cursor.Accept("IF", "EXISTS");
            foreach (var func in cursor.ReadNameList())
                found.DroppedObjects.Add(new DropObjectOp("FUNCTION", func, line));
            found.RecordDdl(line);
        }
    }

    private static void ReadTruncate(Cursor cursor, ParsedMigration found, int line)
    {
        cursor.Accept("TABLE");
        cursor.Accept("ONLY");
        foreach (var table in cursor.ReadNameList())
            found.TruncateTables.Add(new TruncateTableOp(table, line));
        found.RecordDdl(line);
    }

    private static void ReadSet(Cursor cursor, ParsedMigration found)
    {
        if (!cursor.Accept("LOCAL")) cursor.Accept("SESSION");
        if (cursor.Accept("LOCK_TIMEOUT")) found.HasLockTimeout = true;
    }

    private static void ReadVacuum(Cursor cursor, ParsedMigration found, int line)
    {
        var isFull = cursor.Accept("FULL");
        if (!isFull && cursor.HasWordInLeadingParentheses("FULL"))
        {
            isFull = true;
            cursor.SkipParentheses();
        }
        if (!isFull) return;

        cursor.Accept("FREEZE");
        cursor.Accept("VERBOSE");
        cursor.Accept("ANALYZE");
        var table = cursor.ReadName();
        found.TableRewrites.Add(new TableRewriteOp("VACUUM FULL", table, line));
        found.RecordDdl(line);
    }

    private static void ReadCluster(Cursor cursor, ParsedMigration found, int line)
    {
        cursor.Accept("VERBOSE");
        if (cursor.HasLeadingParentheses()) cursor.SkipParentheses();
        var table = cursor.ReadName();
        found.TableRewrites.Add(new TableRewriteOp("CLUSTER", table, line));
        found.RecordDdl(line);
    }

    private static void ReadRefresh(Cursor cursor, ParsedMigration found, int line)
    {
        if (!cursor.Accept("MATERIALIZED", "VIEW")) return;
        var concurrently = cursor.Accept("CONCURRENTLY");
        var viewName = cursor.ReadName();
        var withNoData = cursor.Contains("WITH", "NO", "DATA");
        found.RecordDdl(line);
        if (!concurrently && !withNoData)
            found.PostgresBlockingMaintenances.Add(new PostgresBlockingMaintenanceOp("REFRESH MATERIALIZED VIEW", viewName, line));
    }

    private static void ReadReindex(Cursor cursor, ParsedMigration found, int line)
    {
        var concurrentOption = false;
        if (cursor.HasLeadingParentheses())
        {
            concurrentOption = cursor.HasWordInLeadingParentheses("CONCURRENTLY");
            cursor.SkipParentheses();
        }

        if (!cursor.Accept("INDEX") && !cursor.Accept("TABLE") && !cursor.Accept("SCHEMA") && !cursor.Accept("DATABASE") && !cursor.Accept("SYSTEM"))
            return;

        var concurrently = concurrentOption || cursor.Accept("CONCURRENTLY");
        var targetName = cursor.ReadName();
        found.RecordDdl(line);
        if (!concurrently)
            found.PostgresBlockingMaintenances.Add(new PostgresBlockingMaintenanceOp("REINDEX", targetName, line));
    }

    private static void ReadAlter(Cursor cursor, ParsedMigration found, int line)
    {
        if (cursor.Accept("INDEX"))
        {
            cursor.Accept("IF", "EXISTS");
            var idxName = cursor.Accept("ALL") ? "ALL" : (cursor.ReadName() ?? "ALL");
            if (cursor.Accept("ON"))
            {
                var tbl = cursor.ReadName();
                if (cursor.Accept("REBUILD"))
                {
                    var online = cursor.Contains("ONLINE", "=", "ON");
                    found.IndexRebuilds.Add(new IndexRebuildOp(idxName, tbl, online, line));
                    found.RecordDdl(line);
                }
            }
            return;
        }

        ReadAlterTable(cursor, found, line);
    }

    private static void ReadAlterTable(Cursor cursor, ParsedMigration found, int line)
    {
        if (!cursor.Accept("TABLE")) return;
        cursor.Accept("IF", "EXISTS");
        cursor.Accept("ONLY");
        var table = cursor.ReadName() ?? string.Empty;
        var withNoCheck = cursor.Accept("WITH", "NOCHECK");
        cursor.Accept("WITH", "CHECK");
        found.RecordDdl(line);

        var previousWasAdd = false;
        foreach (var action in cursor.SplitByComma())
        {
            var actionLine = action.Line;

            // T-SQL lists several columns after one ADD. PostgreSQL repeats the verb.
            var isAdd = action.Accept("ADD") || (previousWasAdd && !action.PeekAny(AlterTableVerbs));
            previousWasAdd = isAdd;

            if (isAdd) ReadAdd(action, found, table, withNoCheck, actionLine);
            else if (action.Accept("DROP")) ReadDropColumn(action, found, table, actionLine);
            else if (action.Accept("ALTER")) ReadAlterColumn(action, found, table, actionLine);
            else if (action.Accept("VALIDATE") && action.Accept("CONSTRAINT")) found.RecordValidatedConstraint(table, action.ReadName());
            else if (action.Accept("RENAME") && !action.Peek("CONSTRAINT")) found.Renames.Add(new RenameOp("RENAME", table, actionLine));
        }
    }

    private static void ReadAdd(Cursor action, ParsedMigration found, string table, bool withNoCheck, int line)
    {
        var constraintName = action.Accept("CONSTRAINT") ? action.ReadName() : null;

        if (action.Peek("FOREIGN") || action.Peek("CHECK") || action.Peek("PRIMARY") || action.Peek("UNIQUE") || action.Peek("EXCLUDE") || action.Peek("DEFAULT"))
        {
            var isPrimaryKeyOrDefault = action.Peek("PRIMARY") || action.Peek("DEFAULT");
            var skipsValidation = withNoCheck || action.Contains("NOT", "VALID");
            found.AddConstraints.Add(new AddConstraintOp(table, skipsValidation, isPrimaryKeyOrDefault, line));
            found.RecordConstraint(table, constraintName, action.ReadNotNullCheck(), isValidated: !skipsValidation);
            if (action.Peek("PRIMARY") || action.Peek("UNIQUE"))
                found.RecordKey(table, action.ReadColumnListAfter(action.Peek("PRIMARY") ? ["PRIMARY", "KEY"] : ["UNIQUE"]));
            if (action.Accept("FOREIGN", "KEY"))
            {
                var cols = action.ReadColumnList();
                found.AddForeignKeys.Add(new AddForeignKeyOp(table, cols, line));
            }
            return;
        }

        action.Accept("COLUMN");
        action.Accept("IF", "NOT", "EXISTS");
        var column = action.ReadName();
        if (column is null) return;

        var typeSpec = action.ReadTypeSpec();
        found.RecordColumnType(table, column, typeSpec);

        var hasDefault = action.Contains("DEFAULT") || action.Contains("GENERATED") || action.Contains("IDENTITY")
            || action.Contains("SERIAL") || action.Contains("BIGSERIAL") || action.Contains("SMALLSERIAL") || action.Peek("AS");
        var isNotNull = action.Contains("NOT", "NULL");
        var isUnboundedMax = action.Contains("VARCHAR", "(", "MAX") || action.Contains("NVARCHAR", "(", "MAX");
        var volatileFunc = isNotNull ? action.FindVolatileDefaultFunction() : null;
        found.AddColumns.Add(new AddColumnOp(table, column, isNotNull, hasDefault, isUnboundedMax, line, VolatileDefaultFunction: volatileFunc, TypeSpec: typeSpec));
    }

    private static void ReadDropColumn(Cursor action, ParsedMigration found, string table, int line)
    {
        if (action.Peek("CONSTRAINT")) return;
        action.Accept("COLUMN");
        action.Accept("IF", "EXISTS");
        found.DropColumns.Add(new DropColumnOp(table, action.ReadName(), line));
    }

    private static void ReadAlterColumn(Cursor action, ParsedMigration found, string table, int line)
    {
        action.Accept("COLUMN");
        var column = action.ReadName();

        if (action.Contains("SET", "NOT", "NULL"))
        {
            found.PostgresSetNotNulls.Add(new PostgresSetNotNullOp(table, column ?? string.Empty, line));
            return;
        }

        // Changing or dropping a default, or dropping NOT NULL, only touches metadata.
        var isMetadataOnly = action.Peek("DROP") || action.Contains("SET", "DEFAULT") || action.Contains("SET", "STATISTICS");
        if (!isMetadataOnly)
        {
            action.Accept("SET", "DATA");
            action.Accept("TYPE");
            var newSpec = action.ReadTypeSpec();
            found.AlterColumns.Add(new AlterColumnOp(table, column, line, NewTypeSpec: newSpec));
        }
    }

    private static void ReadDataChange(Cursor cursor, ParsedMigration found)
    {
        // Step over a leading "WITH name AS (...)" to reach the statement it belongs to.
        if (cursor.Peek("WITH")) cursor.SkipToAny("INSERT", "UPDATE", "DELETE", "SELECT");

        var line = cursor.Line;
        if (cursor.Accept("INSERT"))
        {
            if (cursor.SelectsStar()) found.SelectStars.Add(new SelectStarOp("INSERT ... SELECT", line));
            return;
        }

        string verb;
        if (cursor.Accept("UPDATE")) verb = "UPDATE";
        else if (cursor.Accept("DELETE")) verb = "DELETE";
        else return;

        var hasBatchLimit = cursor.Contains("TOP") || cursor.Contains("LIMIT");
        if (cursor.Accept("TOP")) cursor.SkipParentheses();
        cursor.Accept("FROM");
        cursor.Accept("ONLY");
        var table = cursor.ReadName();
        if (table is null || table.StartsWith("@", StringComparison.Ordinal)) return;

        found.Mutations.Add(new MutationOp(verb, table, cursor.ContainsAtTopLevel("WHERE"), hasBatchLimit, line));
    }

    private sealed class Cursor(List<SqlToken> tokens)
    {
        private int _position;

        private SqlToken? Current => _position < tokens.Count ? tokens[_position] : null;

        public int Line => (Current ?? tokens[tokens.Count - 1]).Line;

        public bool Peek(string word) => Current?.IsWord(word) == true;

        public bool PeekAny(HashSet<string> words) => Current is { Kind: SqlTokenKind.Word } token && words.Contains(token.Text);

        public bool HasLeadingParentheses() => Current?.IsSymbol('(') == true;

        public bool HasWordInLeadingParentheses(string word)
        {
            if (Current?.IsSymbol('(') != true) return false;
            var depth = Current.Depth;
            for (var i = _position + 1; i < tokens.Count && tokens[i].Depth > depth; i++)
            {
                if (tokens[i].IsWord(word)) return true;
            }
            return false;
        }

        public bool Accept(params string[] words)
        {
            if (!MatchesAt(_position, words)) return false;
            _position += words.Length;
            return true;
        }

        public bool Contains(params string[] words)
        {
            for (var i = _position; i <= tokens.Count - words.Length; i++)
            {
                if (MatchesAt(i, words)) return true;
            }
            return false;
        }

        public bool ContainsAtTopLevel(string word) =>
            tokens.Skip(_position).Any(t => t.Depth == tokens[0].Depth && t.IsWord(word));

        public void SkipToAny(params string[] words)
        {
            while (Current is { } token && !(token.Depth == tokens[0].Depth && words.Any(token.IsWord)))
                _position++;
        }

        public void SkipParentheses()
        {
            if (Current?.IsSymbol('(') != true) return;
            var depth = Current.Depth;
            do _position++;
            while (Current is { } token && token.Depth > depth);
            _position++;
        }

        /// <summary>Reads "name" or "schema.name" and returns the last part.</summary>
        public string? ReadName()
        {
            if (Current?.IsName != true) return null;
            var name = tokens[_position++].Text;
            while (Current?.IsSymbol('.') == true && _position + 1 < tokens.Count && tokens[_position + 1].IsName)
            {
                name = tokens[_position + 1].Text;
                _position += 2;
            }
            return name;
        }

        public List<string> ReadNameList()
        {
            var names = new List<string>();
            while (ReadName() is { } name)
            {
                names.Add(name);
                if (Current?.IsSymbol(',') != true) break;
                _position++;
            }
            return names;
        }

        /// <summary>Reads a SQL column type (e.g., character varying(200), numeric(18,4), bigint) without consuming trailing constraints.</summary>
        public ColumnTypeSpec? ReadTypeSpec()
        {
            var start = _position;
            if (start >= tokens.Count || tokens[start].Kind != SqlTokenKind.Word || ColumnConstraintKeywords.Contains(tokens[start].Text) || tokens[start].IsWord("SET") || tokens[start].IsWord("DROP"))
                return null;

            var words = new List<string>();
            var idx = start;
            while (idx < tokens.Count && tokens[idx].Kind == SqlTokenKind.Word && !ColumnConstraintKeywords.Contains(tokens[idx].Text) && !tokens[idx].IsWord("USING"))
            {
                words.Add(tokens[idx].Text);
                idx++;
            }

            if (words.Count == 0)
                return null;

            var sb = new System.Text.StringBuilder(string.Join(" ", words));
            if (idx < tokens.Count && tokens[idx].IsSymbol('('))
            {
                var parenDepth = tokens[idx].Depth;
                sb.Append('(');
                idx++;
                while (idx < tokens.Count && tokens[idx].Depth > parenDepth)
                {
                    sb.Append(tokens[idx].Text);
                    idx++;
                }
                if (idx < tokens.Count && tokens[idx].IsSymbol(')'))
                    sb.Append(')');
            }

            return ColumnTypeSpec.TryParse(sb.ToString());
        }

        public void RecordCreateTableColumnTypes(string table, ParsedMigration found)
        {
            var openIdx = -1;
            for (var i = _position; i < tokens.Count; i++)
            {
                if (tokens[i].IsSymbol('('))
                {
                    openIdx = i;
                    break;
                }
            }
            if (openIdx < 0) return;

            var bodyDepth = tokens[openIdx].Depth + 1;
            var elementTokens = new List<SqlToken>();
            for (var i = openIdx + 1; i < tokens.Count; i++)
            {
                if (tokens[i].IsSymbol(')') && tokens[i].Depth == tokens[openIdx].Depth)
                    break;

                if (tokens[i].IsSymbol(',') && tokens[i].Depth == bodyDepth)
                {
                    TryRecordTableColumnElement(table, elementTokens, found);
                    elementTokens = new List<SqlToken>();
                }
                else
                {
                    elementTokens.Add(tokens[i]);
                }
            }
            TryRecordTableColumnElement(table, elementTokens, found);
        }

        private static void TryRecordTableColumnElement(string table, List<SqlToken> elementTokens, ParsedMigration found)
        {
            if (elementTokens.Count < 2) return;
            var c = new Cursor(elementTokens);
            if (c.PeekAny(ColumnConstraintKeywords) || c.Peek("FOREIGN") || c.Peek("EXCLUDE") || c.Peek("LIKE"))
                return;

            var colName = c.ReadName();
            if (string.IsNullOrEmpty(colName)) return;
            var spec = c.ReadTypeSpec();
            found.RecordColumnType(table, colName, spec);
        }

        public string? FindVolatileDefaultFunction()
        {
            for (var i = _position; i < tokens.Count; i++)
            {
                if (!tokens[i].IsWord("DEFAULT")) continue;
                for (var j = i + 1; j < Math.Min(tokens.Count, i + 6); j++)
                {
                    if (tokens[j].IsWord("NEWID")) return "NEWID()";
                    if (tokens[j].IsWord("RAND")) return "RAND()";
                    if (tokens[j].IsWord("NEWSEQUENTIALID")) return "NEWSEQUENTIALID()";
                }
            }
            return null;
        }

        /// <summary>Reads "(a, b DESC)" as a, b. Returns nothing for expression indexes such as (lower(email)).</summary>
        public List<string> ReadColumnList()
        {
            var columns = new List<string>();
            if (Current?.IsSymbol('(') != true) return columns;

            var start = _position + 1;
            SkipParentheses();
            var expectName = true;
            for (var i = start; i < _position - 1; i++)
            {
                if (tokens[i].IsSymbol('(')) return new List<string>();
                if (expectName && tokens[i].IsName) columns.Add(tokens[i].Text);
                expectName = tokens[i].IsSymbol(',');
            }
            return columns;
        }

        /// <summary>
        /// Reads CHECK (a IS NOT NULL AND b IS NOT NULL) as a, b, without moving the cursor.
        /// Returns nothing for any other condition, because it does not prove that a column is non-null.
        /// </summary>
        public List<string> ReadNotNullCheck()
        {
            var columns = new List<string>();
            var open = _position + 1;
            if (!Peek("CHECK") || open >= tokens.Count || !tokens[open].IsSymbol('(')) return columns;

            var condition = tokens.Skip(open + 1)
                .TakeWhile(t => t.Depth > tokens[open].Depth)
                .Where(t => !t.IsSymbol('(') && !t.IsSymbol(')'))
                .ToList();
            var reader = new Cursor(condition);
            do
            {
                if (reader.ReadName() is not { } column || !reader.Accept("IS", "NOT", "NULL")) return new List<string>();
                columns.Add(column);
            }
            while (reader.Accept("AND"));
            return reader.Current is null ? columns : new List<string>();
        }

        /// <summary>Reads the column list that follows the given words, without moving the cursor.</summary>
        public List<string> ReadColumnListAfter(params string[] words)
        {
            for (var i = _position; i <= tokens.Count - words.Length; i++)
            {
                if (MatchesAt(i, words)) return new Cursor(tokens) { _position = i + words.Length }.ReadColumnList();
            }
            return new List<string>();
        }

        public IEnumerable<Cursor> SplitByComma()
        {
            var part = new List<SqlToken>();
            foreach (var token in tokens.Skip(_position))
            {
                if (token.IsSymbol(',') && token.Depth == tokens[0].Depth)
                {
                    if (part.Count > 0) yield return new Cursor(part);
                    part = new List<SqlToken>();
                }
                else
                {
                    part.Add(token);
                }
            }
            if (part.Count > 0) yield return new Cursor(part);
        }

        /// <summary>True for SELECT * or SELECT t.*, but not for COUNT(*), a * b, EXISTS (SELECT * ...) or IN (SELECT * ...).</summary>
        public bool SelectsStar()
        {
            for (var i = _position; i < tokens.Count; i++)
            {
                if (!tokens[i].IsWord("SELECT")) continue;
                if (i >= 2 && tokens[i - 1].IsSymbol('(') && (tokens[i - 2].IsWord("EXISTS") || tokens[i - 2].IsWord("IN"))) continue;

                for (var j = i + 1; j < tokens.Count && !(tokens[j].Depth == tokens[i].Depth && tokens[j].IsWord("FROM")); j++)
                {
                    if (!tokens[j].IsSymbol('*') || tokens[j].Depth != tokens[i].Depth) continue;
                    var before = tokens[j - 1];
                    if (before.IsWord("SELECT") || before.IsWord("DISTINCT") || before.IsWord("ALL") || before.IsSymbol(',') || before.IsSymbol('.'))
                        return true;
                }
            }
            return false;
        }

        private bool MatchesAt(int index, string[] words)
        {
            if (index + words.Length > tokens.Count) return false;
            for (var i = 0; i < words.Length; i++)
            {
                var token = tokens[index + i];
                var matches = token.Kind == SqlTokenKind.Symbol ? token.Text == words[i] : token.IsWord(words[i]);
                if (!matches) return false;
            }
            return true;
        }
    }
}
