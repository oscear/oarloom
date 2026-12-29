using System.Text;

namespace Oarloom.Core.Query;

/// <summary>光标处该补全什么。</summary>
public enum CompletionKind
{
    /// <summary>光标在字符串 / 注释里，或者正在给表起别名：不弹。</summary>
    None,
    /// <summary>语句开头：只给关键字。</summary>
    Keywords,
    /// <summary>FROM / JOIN / UPDATE / INTO 之后：表和视图。</summary>
    Tables,
    /// <summary>「x.」之后：x 是别名或表名时给它的字段，是库 / 模式名时给它下面的表。</summary>
    Qualified,
    /// <summary>INSERT INTO t ( 之后：t 的字段。</summary>
    InsertColumns,
    /// <summary>SELECT / WHERE / ON / SET 等：语句里涉及的表的字段 + 表 + 关键字。</summary>
    General
}

/// <summary>语句里引用到的表：FROM users u → (null, users, u)。</summary>
public sealed record TableReference(string? Schema, string Name, string? Alias);

/// <summary>
/// 补全上下文。PrefixStart 是已输入的前缀在全文里的起点，补全时替换 [PrefixStart, 光标)。
/// </summary>
public sealed record CompletionContext(CompletionKind Kind, string Prefix, int PrefixStart, string? Qualifier, IReadOnlyList<TableReference> Tables);

/// <summary>
/// 分析光标所在语句，决定补全候选的类别（思路参考 DBeaver SQLCompletionAnalyzer / DbGate analyseQuerySources）：
/// 取光标所在语句 → 判断是否在字符串、注释里 → 取正在输入的词和前面的限定名 → 看前一个关键字 → 解析语句里的表和别名。
/// 语句多半是输入到一半的，解析一律容错，解析不出来的部分直接忽略。
/// </summary>
public static class SqlCompletionAnalyzer
{
    private enum T { Word, Quoted, Comma, Open, Close, Dot, Other }

    private readonly record struct Tok(T Kind, string Text, int Pos)
    {
        public string Upper => Text.ToUpperInvariant();
        /// <summary>去掉引号后的名字。</summary>
        public string Name => Kind == T.Quoted && Text.Length >= 2 ? Text[1..^1] : Text;
    }

    public static CompletionContext Analyze(string text, int caret, SqlDialect? dialect = null)
    {
        dialect ??= SqlDialect.Generic;
        caret = Math.Clamp(caret, 0, text.Length);

        // 1. 光标所在语句
        var (stmtStart, stmtEnd) = (0, text.Length);
        foreach (var st in SqlScriptReader.Split(text, dialect))
        {
            if (st.End < caret) { stmtStart = (int)st.End + 1; continue; }
            if (st.Start <= caret) { stmtStart = (int)st.Start; stmtEnd = (int)st.End; }
            else stmtEnd = (int)st.Start;
            break;
        }
        stmtStart = Math.Min(stmtStart, caret);
        stmtEnd = Math.Max(stmtEnd, caret);

        // 2. 词法（顺带判断光标是否落在字符串 / 注释里）
        var tokens = Tokenize(text, stmtStart, stmtEnd, caret, dialect, out var insideLiteral);
        var empty = Array.Empty<TableReference>();
        if (insideLiteral) return new CompletionContext(CompletionKind.None, "", caret, null, empty);

        // 3. 正在输入的词、限定名
        var prefixStart = caret;
        while (prefixStart > stmtStart && IsIdentChar(text[prefixStart - 1])) prefixStart--;
        var prefix = text[prefixStart..caret];
        if (prefix.Length > 0 && char.IsDigit(prefix[0])) return new CompletionContext(CompletionKind.None, prefix, prefixStart, null, empty);

        var tables = ParseTables(tokens);
        var before = tokens.Where(t => t.Pos < prefixStart).ToList();

        if (prefixStart > stmtStart && text[prefixStart - 1] == '.' && before.Count >= 2 && before[^1].Kind == T.Dot && before[^2].Kind is T.Word or T.Quoted)
            return new CompletionContext(CompletionKind.Qualified, prefix, prefixStart, before[^2].Name, tables);

        if (before.Count == 0) return new CompletionContext(CompletionKind.Keywords, prefix, prefixStart, null, tables);

        // 4. 前一个关键字
        var last = before[^1];
        var lastUpper = last.Upper;
        if (last.Kind == T.Word && IsTableKeyword(lastUpper, before))
            return new CompletionContext(CompletionKind.Tables, prefix, prefixStart, null, tables);

        // FROM a, | → 表
        if (last.Kind == T.Comma && InFromList(before))
            return new CompletionContext(CompletionKind.Tables, prefix, prefixStart, null, tables);

        // FROM users | → 正在写别名，不弹
        if (last.Kind is T.Word or T.Quoted && !IsKeyword(lastUpper) && before.Count >= 2)
        {
            var kw = before[^2];
            if (kw.Kind == T.Word && IsTableKeyword(kw.Upper, before.Take(before.Count - 1).ToList()) || kw.Kind == T.Word && kw.Upper == "AS")
                return new CompletionContext(CompletionKind.None, prefix, prefixStart, null, tables);
        }

        // INSERT INTO t (a, | → t 的字段
        if (InsertColumnList(before) is { } insertTable)
            return new CompletionContext(CompletionKind.InsertColumns, prefix, prefixStart, insertTable, tables);

        return new CompletionContext(CompletionKind.General, prefix, prefixStart, null, tables);
    }

    public static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' || c > 127 && !char.IsWhiteSpace(c) && !char.IsPunctuation(c);

    private static bool IsTableKeyword(string upper, IReadOnlyList<Tok> before) =>
        upper is "FROM" or "JOIN" or "UPDATE" or "INTO" or "TABLE" or "DESCRIBE" or "DESC" or "TRUNCATE" or "STRAIGHT_JOIN"
        // DESC 在 ORDER BY 里是排序方向，不是 DESCRIBE
        && !(upper == "DESC" && before.Count > 1);

    private static bool InFromList(List<Tok> before)
    {
        var depth = 0;
        for (var i = before.Count - 1; i >= 0; i--)
        {
            var t = before[i];
            if (t.Kind == T.Close) depth++;
            else if (t.Kind == T.Open) { if (depth == 0) return false; depth--; }
            else if (depth == 0 && t.Kind == T.Word && IsKeyword(t.Upper))
                return t.Upper is "FROM" or "JOIN";
        }
        return false;
    }

    private static string? InsertColumnList(List<Tok> before)
    {
        var depth = 0;
        for (var i = before.Count - 1; i >= 0; i--)
        {
            var t = before[i];
            if (t.Kind == T.Close) { depth++; continue; }
            if (t.Kind == T.Open)
            {
                if (depth > 0) { depth--; continue; }
                // ( 前面是表名，再前面是 INTO
                var j = i - 1;
                if (j < 0 || before[j].Kind is not (T.Word or T.Quoted)) return null;
                var name = before[j].Name;
                j--;
                if (j >= 1 && before[j].Kind == T.Dot) j -= 2;
                return j >= 0 && before[j].Kind == T.Word && before[j].Upper == "INTO" ? name : null;
            }
            if (depth == 0 && t.Kind == T.Word && IsKeyword(t.Upper)) return null;
        }
        return null;
    }

    private static readonly HashSet<string> AliasStopWords = new()
    {
        "WHERE", "ON", "USING", "SET", "VALUES", "ORDER", "GROUP", "HAVING", "LIMIT", "OFFSET", "UNION", "EXCEPT", "INTERSECT",
        "MINUS", "WINDOW", "PARTITION", "FOR", "RETURNING", "LEFT", "RIGHT", "INNER", "FULL", "CROSS", "NATURAL", "OUTER", "JOIN",
        "STRAIGHT_JOIN", "SELECT", "WHEN", "LOCK", "FETCH", "DEFAULT", "AS", "SELECT", "FROM", "INTO", "UPDATE", "DELETE"
    };

    private static bool IsKeyword(string upper) => AliasStopWords.Contains(upper) || SqlKeywords.All.Contains(upper);

    /// <summary>从语句里找出 FROM / JOIN / UPDATE / INTO 后面的表及别名。子查询派生表跳过。</summary>
    private static List<TableReference> ParseTables(List<Tok> tokens)
    {
        var result = new List<TableReference>();
        var inFromList = false;
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            var up = t.Kind == T.Word ? t.Upper : "";
            var startsRef = up is "FROM" or "JOIN" or "UPDATE" or "INTO" or "STRAIGHT_JOIN" || t.Kind == T.Comma && inFromList;
            if (t.Kind == T.Word && up is not ("FROM" or "JOIN") && IsKeyword(up)) inFromList = false;
            if (t.Kind is T.Open or T.Close) inFromList = false;
            if (!startsRef) continue;
            if (up is "FROM" or "JOIN") inFromList = up == "FROM";
            if (up == "JOIN") inFromList = false;

            var j = i + 1;
            if (j >= tokens.Count) break;
            if (tokens[j].Kind == T.Open)
            {
                // 派生表：跳过括号，别名不登记（没有字段信息）
                var depth = 0;
                for (; j < tokens.Count; j++)
                {
                    if (tokens[j].Kind == T.Open) depth++;
                    else if (tokens[j].Kind == T.Close && --depth == 0) break;
                }
                continue;
            }
            if (tokens[j].Kind is not (T.Word or T.Quoted) || tokens[j].Kind == T.Word && IsKeyword(tokens[j].Upper)) continue;

            string? schema = null;
            var name = tokens[j].Name;
            if (j + 2 < tokens.Count && tokens[j + 1].Kind == T.Dot && tokens[j + 2].Kind is T.Word or T.Quoted)
            {
                schema = name;
                name = tokens[j + 2].Name;
                j += 2;
            }
            j++;
            string? alias = null;
            if (j < tokens.Count && tokens[j].Kind == T.Word && tokens[j].Upper == "AS") j++;
            if (j < tokens.Count && (tokens[j].Kind == T.Quoted || tokens[j].Kind == T.Word && !IsKeyword(tokens[j].Upper)))
                alias = tokens[j].Name;
            result.Add(new TableReference(schema, name, alias));
            if (up == "FROM" || t.Kind == T.Comma) inFromList = true;
        }
        return result;
    }

    private static List<Tok> Tokenize(string s, int from, int to, int caret, SqlDialect dialect, out bool caretInLiteral)
    {
        var list = new List<Tok>();
        caretInLiteral = false;
        var i = from;
        while (i < to)
        {
            var c = s[i];
            var start = i;
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '-' && i + 1 < to && s[i + 1] == '-' || c == '#' && dialect.HashComments)
            {
                while (i < to && s[i] != '\n') i++;
                if (caret > start && caret <= i) caretInLiteral = true;
                continue;
            }
            if (c == '/' && i + 1 < to && s[i + 1] == '*')
            {
                var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 || end + 2 > to ? to : end + 2;
                if (caret > start && (caret < i || end < 0)) caretInLiteral = true;
                continue;
            }
            if (c is '\'' or '"' or '`' || c == '$' && dialect.DollarQuotes && i + 1 < to && s[i + 1] == '$')
            {
                var close = c == '$' ? "$$" : c.ToString();
                i += close.Length;
                var closed = false;
                while (i < to)
                {
                    if (s[i] == '\\' && dialect.BackslashEscapes && c == '\'') { i += 2; continue; }
                    if (string.CompareOrdinal(s, i, close, 0, close.Length) == 0)
                    {
                        if (close.Length == 1 && i + 1 < to && s[i + 1] == c) { i += 2; continue; }
                        i += close.Length;
                        closed = true;
                        break;
                    }
                    i++;
                }
                i = Math.Min(i, to);
                if (c == '\'' || c == '$')
                {
                    if (caret > start && (caret < i || !closed)) caretInLiteral = true;
                }
                else
                {
                    // 引号标识符：光标在里面时仍可补全，当作普通词
                    list.Add(new Tok(T.Quoted, s[start..i], start));
                }
                continue;
            }
            if (IsIdentChar(c))
            {
                while (i < to && IsIdentChar(s[i])) i++;
                list.Add(new Tok(T.Word, s[start..i], start));
                continue;
            }
            i++;
            list.Add(new Tok(c switch { ',' => T.Comma, '(' => T.Open, ')' => T.Close, '.' => T.Dot, _ => T.Other }, c.ToString(), start));
        }
        return list;
    }
}

/// <summary>补全候选里的关键字（常用 SQL，各引擎通用部分）。</summary>
public static class SqlKeywords
{
    public static readonly string[] Common =
    [
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT", "NULL", "IS", "IN", "LIKE", "BETWEEN", "EXISTS", "AS", "ON", "USING",
        "JOIN", "LEFT JOIN", "RIGHT JOIN", "INNER JOIN", "FULL JOIN", "CROSS JOIN", "GROUP BY", "ORDER BY", "HAVING", "LIMIT",
        "OFFSET", "UNION", "UNION ALL", "DISTINCT", "INSERT INTO", "VALUES", "UPDATE", "SET", "DELETE FROM", "CREATE TABLE",
        "ALTER TABLE", "DROP TABLE", "TRUNCATE TABLE", "CREATE INDEX", "CREATE VIEW", "PRIMARY KEY", "FOREIGN KEY", "REFERENCES",
        "DEFAULT", "CONSTRAINT", "UNIQUE", "CHECK", "CASE", "WHEN", "THEN", "ELSE", "END", "ASC", "DESC", "WITH", "RETURNING",
        "COUNT", "SUM", "AVG", "MIN", "MAX", "COALESCE", "CAST", "BEGIN", "COMMIT", "ROLLBACK", "EXPLAIN", "SHOW", "DESCRIBE",
        "TRUE", "FALSE", "INTERVAL", "ALL", "ANY", "PARTITION BY", "OVER", "INDEX", "TABLE", "VIEW", "DATABASE", "SCHEMA"
    ];

    public static readonly HashSet<string> All = new(Common.SelectMany(k => k.Split(' ')), StringComparer.OrdinalIgnoreCase);
}
