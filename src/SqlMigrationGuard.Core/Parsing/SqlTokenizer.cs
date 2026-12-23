namespace SqlMigrationGuard.Core.Parsing;

internal enum SqlTokenKind
{
    Word,
    QuotedName,
    String,
    Symbol
}

// Depth is the parenthesis nesting level the token sits at; a bracket itself has the outer level.
internal sealed record SqlToken(SqlTokenKind Kind, string Text, int Line, int Depth, bool StartsLine, bool IsDollarQuoted = false)
{
    public bool IsWord(string word) =>
        Kind == SqlTokenKind.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);

    public bool IsSymbol(char symbol) => Kind == SqlTokenKind.Symbol && Text[0] == symbol;

    public bool IsName => Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName;
}

/// <summary>
/// Splits SQL into tokens. Comments are dropped, and string literals (including PostgreSQL E'' and
/// $tag$ quoting) become a single token, so SQL keywords inside them are never mistaken for statements.
/// </summary>
internal static class SqlTokenizer
{
    public static List<SqlToken> Tokenize(string sql, int initialLine = 1)
    {
        var tokens = new List<SqlToken>();
        var i = 0;
        var line = initialLine;
        var depth = 0;
        var startsLine = true;

        void Add(SqlTokenKind kind, string text, int atLine, int atDepth, bool isDollarQuoted = false)
        {
            tokens.Add(new SqlToken(kind, text, atLine, atDepth, startsLine, isDollarQuoted));
            startsLine = false;
        }

        // Moves to the given position, counting the line breaks passed on the way.
        void AdvanceTo(int end)
        {
            for (; i < end && i < sql.Length; i++)
            {
                if (sql[i] == '\n') line++;
            }
        }

        while (i < sql.Length)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (c == '\n')
            {
                line++;
                i++;
                startsLine = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '-' && next == '-')
            {
                while (i < sql.Length && sql[i] != '\n') i++;
            }
            else if (c == '/' && next == '*')
            {
                AdvanceTo(FindBlockCommentEnd(sql, i));
            }
            else if (c == '\'')
            {
                ReadString(i, backslashEscapes: false);
            }
            else if (c is '"' or '`' or '[' && TryFindNameEnd(sql, i, out var nameEnd))
            {
                var startLine = line;
                var text = sql.Substring(i + 1, nameEnd - i - 1);
                AdvanceTo(nameEnd + 1);
                Add(SqlTokenKind.QuotedName, text, startLine, depth);
            }
            else if (c == '$' && TryFindDollarQuoteEnd(sql, i, out var contentStart, out var contentLength, out var dollarEnd))
            {
                var startLine = line;
                var innerText = sql.Substring(contentStart, contentLength);
                AdvanceTo(dollarEnd);
                Add(SqlTokenKind.String, innerText, startLine, depth, isDollarQuoted: true);
            }
            else if (IsWordChar(c))
            {
                var start = i;
                while (i < sql.Length && (IsWordChar(sql[i]) || sql[i] == '$')) i++;
                var word = sql.Substring(start, i - start);

                // N'...', E'...', B'...' and X'...' are string literals with a one-letter prefix.
                if (i < sql.Length && sql[i] == '\'' && word.Length == 1 && "NnEeBbXx".IndexOf(word[0]) >= 0)
                    ReadString(i, backslashEscapes: word[0] is 'E' or 'e');
                else
                    Add(SqlTokenKind.Word, word, line, depth);
            }
            else
            {
                if (c == ')' && depth > 0) depth--;
                Add(SqlTokenKind.Symbol, c.ToString(), line, depth);
                if (c == '(') depth++;
                i++;
            }
        }

        return tokens;

        void ReadString(int quote, bool backslashEscapes)
        {
            var startLine = line;
            var end = quote + 1;
            while (end < sql.Length)
            {
                if (backslashEscapes && sql[end] == '\\')
                {
                    end += 2;
                }
                else if (sql[end] != '\'')
                {
                    end++;
                }
                else if (end + 1 < sql.Length && sql[end + 1] == '\'')
                {
                    end += 2;
                }
                else
                {
                    end++;
                    break;
                }
            }
            var hasClosingQuote = end <= sql.Length && end > quote + 1 && sql[end - 1] == '\'';
            var rawLen = Math.Max(0, (hasClosingQuote ? end - 1 : Math.Min(end, sql.Length)) - (quote + 1));
            var unescaped = sql.Substring(quote + 1, rawLen).Replace("''", "'");
            AdvanceTo(end);
            Add(SqlTokenKind.String, unescaped, startLine, depth);
        }
    }

    // '#' and '@' keep temp tables and variables in one token.
    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '#' or '@';

    private static int FindBlockCommentEnd(string sql, int start)
    {
        // Both SQL Server and PostgreSQL allow nested block comments.
        var level = 0;
        for (var i = start; i + 1 < sql.Length; i++)
        {
            if (sql[i] == '/' && sql[i + 1] == '*')
            {
                level++;
                i++;
            }
            else if (sql[i] == '*' && sql[i + 1] == '/')
            {
                level--;
                i++;
                if (level == 0) return i + 1;
            }
        }
        return sql.Length;
    }

    private static bool TryFindNameEnd(string sql, int start, out int end)
    {
        end = -1;

        // PostgreSQL also uses square brackets for arrays: '{}'::text[] and tags[1].
        if (sql[start] == '[' && (start + 1 >= sql.Length || sql[start + 1] == ']' || char.IsDigit(sql[start + 1])))
            return false;

        end = sql.IndexOf(sql[start] == '[' ? ']' : sql[start], start + 1);
        return end > start;
    }

    private static bool TryFindDollarQuoteEnd(string sql, int start, out int contentStart, out int contentLength, out int end)
    {
        contentStart = -1;
        contentLength = 0;
        end = -1;
        var tagEnd = start + 1;
        while (tagEnd < sql.Length && (char.IsLetterOrDigit(sql[tagEnd]) || sql[tagEnd] == '_')) tagEnd++;
        if (tagEnd >= sql.Length || sql[tagEnd] != '$') return false;

        var tag = sql.Substring(start, tagEnd - start + 1);
        contentStart = tagEnd + 1;
        var close = sql.IndexOf(tag, contentStart, StringComparison.Ordinal);
        if (close < 0)
        {
            contentLength = sql.Length - contentStart;
            end = sql.Length;
        }
        else
        {
            contentLength = close - contentStart;
            end = close + tag.Length;
        }
        return true;
    }
}
