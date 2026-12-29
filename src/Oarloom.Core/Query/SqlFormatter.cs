using System.Text;

namespace Oarloom.Core.Query;

/// <summary>
/// 美化 SQL。规则参考 sql-formatter 的 standard 风格：
///  - 子句关键字（SELECT / FROM / WHERE / GROUP BY / ORDER BY / SET / VALUES …）独占一行，内容缩进一级；
///  - SELECT 列表、SET 列表逗号结尾每项一行；AND / OR、JOIN 另起一行；
///  - 含子查询、CASE 的括号展开缩进，函数调用和值列表 IN (1, 2, 3) 留在一行；
///  - CASE 的 WHEN / ELSE 各占一行；BETWEEN … AND 不换行；
///  - 关键字转大写，标识符、字符串、注释、$$ 函数体原样保留；
///  - 存储过程 / 触发器等过程体只把关键字转大写，不重排（结构太多样，重排容易改坏语义）。
/// 语句拆分复用 <see cref="SqlScriptReader"/>，语句之间的注释、DELIMITER 指令原样保留。输出幂等。
/// </summary>
public sealed class SqlFormatter
{
    private readonly SqlDialect _dialect;
    private readonly string _indentUnit;

    public SqlFormatter(SqlDialect? dialect = null, string indent = "    ")
    {
        _dialect = dialect ?? SqlDialect.Generic;
        _indentUnit = indent;
    }

    public string Format(string script)
    {
        var statements = SqlScriptReader.Split(script, _dialect);
        if (statements.Count == 0) return script.Trim();

        var sb = new StringBuilder();
        long prevEnd = 0;
        for (var i = 0; i < statements.Count; i++)
        {
            var st = statements[i];
            var gap = script[(int)prevEnd..(int)st.Start];
            var text = st.Text;
            // 上一条分号后面同一行的注释被读进了这一条的开头，挪回去当上一条的行尾注释
            if (i > 0 && !gap.Contains('\n') && (text.StartsWith("--") || text.StartsWith('#') && _dialect.HashComments))
            {
                var nl = text.IndexOf('\n');
                gap += (nl < 0 ? text : text[..nl]) + "\n";
                text = nl < 0 ? "" : text[(nl + 1)..].TrimStart();
            }
            AppendGap(sb, gap, first: i == 0);
            if (text.Length > 0) sb.Append(FormatStatement(text));
            prevEnd = st.End;
        }
        AppendGap(sb, script[(int)prevEnd..], first: false, last: true);
        return sb.ToString().TrimEnd() + (script.EndsWith('\n') ? "\n" : "");
    }

    /// <summary>
    /// 语句之间的文本：开头是上一条的分隔符（; 或 DELIMITER 设定的符号），其余只可能是空白、注释、DELIMITER 指令、达梦的 /。
    /// 分隔符紧跟上一条语句，同一行的行尾注释留在行尾，其余内容逐行保留；语句之间没有这些内容时空一行。
    /// </summary>
    private static void AppendGap(StringBuilder sb, string gap, bool first, bool last = false)
    {
        var rest = gap;
        if (!first)
        {
            var text = gap.TrimStart();
            var delimLength = 0;
            while (delimLength < text.Length && !char.IsWhiteSpace(text[delimLength])
                   && !text.AsSpan(delimLength).StartsWith("--") && !text.AsSpan(delimLength).StartsWith("/*"))
                delimLength++;
            if (delimLength > 0 && !text.StartsWith("DELIMITER", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append(text[..delimLength]);
                rest = text[delimLength..];
            }
            // 分隔符后同一行的注释
            var lineEnd = rest.IndexOf('\n');
            var sameLine = (lineEnd < 0 ? rest : rest[..lineEnd]).Trim();
            if (sameLine.StartsWith("--") || sameLine.StartsWith('#') || sameLine.StartsWith("/*"))
            {
                sb.Append(' ').Append(sameLine);
                rest = lineEnd < 0 ? "" : rest[(lineEnd + 1)..];
            }
        }
        var lines = rest.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Trim().Length > 0).ToList();
        if (first)
        {
            foreach (var l in lines) sb.Append(l.Trim()).Append('\n');
            return;
        }
        if (lines.Count > 0)
        {
            sb.Append('\n');
            foreach (var l in lines) sb.Append(l.Trim()).Append('\n');
        }
        else if (!last)
        {
            sb.Append("\n\n");
        }
    }

    // ================= 词法 =================

    private enum K { Word, QuotedIdent, String, Number, Variable, Operator, Comma, Open, Close, Dot, LineComment, BlockComment }

    private sealed class Tok(K kind, string text, bool newlineBefore)
    {
        public K Kind = kind;
        public string Text = text;
        public readonly bool NewlineBefore = newlineBefore;
        public string Upper => Kind == K.Word ? Text.ToUpperInvariant() : Text;
    }

    private List<Tok> Tokenize(string s)
    {
        var list = new List<Tok>();
        var i = 0;
        var newline = false;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c)) { if (c == '\n') newline = true; i++; continue; }
            var start = i;
            K kind;
            if (c == '-' && At(s, i + 1) == '-' || c == '#' && _dialect.HashComments)
            {
                while (i < s.Length && s[i] != '\n') i++;
                kind = K.LineComment;
            }
            else if (c == '/' && At(s, i + 1) == '*')
            {
                var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? s.Length : end + 2;
                kind = K.BlockComment;
            }
            else if (c is '\'' or '"' or '`' || c == '[' && !_dialect.DollarQuotes && !_dialect.BackslashEscapes)
            {
                var close = c == '[' ? ']' : c;
                i++;
                while (i < s.Length)
                {
                    if (s[i] == '\\' && _dialect.BackslashEscapes && c != '`' && c != '[') { i += 2; continue; }
                    if (s[i] == close)
                    {
                        if (At(s, i + 1) == close && c != '[') { i += 2; continue; }
                        i++;
                        break;
                    }
                    i++;
                }
                i = Math.Min(i, s.Length);
                kind = c == '\'' ? K.String : K.QuotedIdent;
                // PG 的 E'..' / N'..' / X'..' 前缀和字符串连在一起
                if (c == '\'' && list.Count > 0 && list[^1].Kind == K.Word && list[^1].Text.Length == 1 && !newline
                    && start > 0 && !char.IsWhiteSpace(s[start - 1]))
                {
                    var prefix = list[^1];
                    list.RemoveAt(list.Count - 1);
                    list.Add(new Tok(K.String, prefix.Text + s[start..Math.Min(i, s.Length)], prefix.NewlineBefore));
                    newline = false;
                    continue;
                }
            }
            else if (c == '$' && _dialect.DollarQuotes && TryDollar(s, i) is var dollarEnd && dollarEnd > i)
            {
                i = dollarEnd;
                kind = K.String;
            }
            else if (char.IsDigit(c) || c == '.' && char.IsDigit(At(s, i + 1)))
            {
                if (c == '0' && At(s, i + 1) is 'x' or 'X') i += 2;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '.' ||
                       (s[i] is '+' or '-' && s[i - 1] is 'e' or 'E' && !s[start..i].StartsWith("0x", StringComparison.OrdinalIgnoreCase)))) i++;
                kind = K.Number;
            }
            else if (char.IsLetter(c) || c == '_' || c > 127)
            {
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] is '_' or '$' || s[i] > 127 && !char.IsWhiteSpace(s[i]))) i++;
                kind = K.Word;
            }
            else if (c is '@' or '?' || c == ':' && char.IsLetter(At(s, i + 1)) || c == '$' && char.IsDigit(At(s, i + 1)))
            {
                i++;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] is '_' or '@' or '.' or '$')) i++;
                kind = K.Variable;
            }
            else if (c == ',') { i++; kind = K.Comma; }
            else if (c == '(') { i++; kind = K.Open; }
            else if (c == ')') { i++; kind = K.Close; }
            else if (c == '.') { i++; kind = K.Dot; }
            else
            {
                // 多字符运算符取最长匹配
                var op = Operators.FirstOrDefault(o => string.CompareOrdinal(s, i, o, 0, o.Length) == 0) ?? c.ToString();
                i += op.Length;
                kind = K.Operator;
            }
            list.Add(new Tok(kind, s[start..i], newline));
            newline = false;
        }
        return MergePhrases(list);
    }

    private static char At(string s, int i) => i < s.Length ? s[i] : '\0';

    private static int TryDollar(string s, int i)
    {
        var j = i + 1;
        while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '_')) j++;
        if (j >= s.Length || s[j] != '$' || (j > i + 1 && char.IsDigit(s[i + 1]))) return i;
        var tag = s[i..(j + 1)];
        var end = s.IndexOf(tag, j + 1, StringComparison.Ordinal);
        return end < 0 ? s.Length : end + tag.Length;
    }

    private static readonly string[] Operators =
        ["->>", "<=>", "<>", "!=", "<=", ">=", "||", "&&", "::", ":=", "->", "<<", ">>", "=>", "@>", "<@", "#>>", "#>", "~*", "!~*", "!~"];

    /// <summary>把 GROUP BY、LEFT OUTER JOIN 这类多词关键字合成一个词。</summary>
    private static List<Tok> MergePhrases(List<Tok> tokens)
    {
        var result = new List<Tok>(tokens.Count);
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Kind == K.Word)
            {
                foreach (var phrase in Phrases)
                {
                    if (!string.Equals(phrase[0], t.Text, StringComparison.OrdinalIgnoreCase) || i + phrase.Length > tokens.Count) continue;
                    var ok = true;
                    for (var k = 1; k < phrase.Length && ok; k++)
                        ok = tokens[i + k].Kind == K.Word && string.Equals(tokens[i + k].Text, phrase[k], StringComparison.OrdinalIgnoreCase);
                    if (!ok) continue;
                    t = new Tok(K.Word, string.Join(' ', tokens.Skip(i).Take(phrase.Length).Select(x => x.Text)), t.NewlineBefore);
                    i += phrase.Length - 1;
                    break;
                }
            }
            result.Add(t);
        }
        return result;
    }

    private static readonly string[][] Phrases = new[]
    {
        "ON DUPLICATE KEY UPDATE", "NATURAL LEFT OUTER JOIN", "NATURAL RIGHT OUTER JOIN", "LEFT OUTER JOIN", "RIGHT OUTER JOIN", "FULL OUTER JOIN",
        "NATURAL LEFT JOIN", "NATURAL RIGHT JOIN", "NATURAL INNER JOIN", "INSERT IGNORE INTO", "WITH RECURSIVE", "ORDER SIBLINGS BY",
        "LEFT JOIN", "RIGHT JOIN", "FULL JOIN", "INNER JOIN", "CROSS JOIN", "NATURAL JOIN", "CROSS APPLY", "OUTER APPLY",
        "GROUP BY", "ORDER BY", "PARTITION BY", "INSERT INTO", "REPLACE INTO", "DELETE FROM", "UNION ALL", "UNION DISTINCT",
        "EXCEPT ALL", "INTERSECT ALL", "SELECT DISTINCT", "FOR UPDATE", "FOR SHARE", "DEFAULT VALUES", "IS NOT", "NOT IN", "NOT LIKE",
        "NOT BETWEEN", "NOT EXISTS", "ON CONFLICT", "DO NOTHING", "DO UPDATE", "PRIMARY KEY", "FOREIGN KEY", "CREATE TABLE",
        "CREATE TEMPORARY TABLE", "IF NOT EXISTS", "IF EXISTS", "NULLS FIRST", "NULLS LAST"
    }.Select(p => p.Split(' ')).OrderByDescending(p => p.Length).ToArray();

    // ================= 关键字分类 =================

    private static readonly HashSet<string> Clauses = new(StringComparer.Ordinal)
    {
        "SELECT", "SELECT DISTINCT", "FROM", "WHERE", "GROUP BY", "HAVING", "ORDER BY", "ORDER SIBLINGS BY", "LIMIT", "OFFSET",
        "SET", "VALUES", "INSERT INTO", "INSERT IGNORE INTO", "REPLACE INTO", "UPDATE", "DELETE FROM", "DELETE",
        "WITH", "WITH RECURSIVE", "RETURNING", "ON DUPLICATE KEY UPDATE", "WINDOW", "ON CONFLICT", "DO UPDATE", "FETCH",
        "START WITH", "CONNECT BY"
    };

    private static readonly HashSet<string> SetOperations = new(StringComparer.Ordinal)
    {
        "UNION", "UNION ALL", "UNION DISTINCT", "EXCEPT", "EXCEPT ALL", "INTERSECT", "INTERSECT ALL", "MINUS"
    };

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "ADD", "ALL", "ALTER", "AND", "ANY", "AS", "ASC", "AUTO_INCREMENT", "BEGIN", "BETWEEN", "BY", "CALL", "CASCADE", "CASE",
        "CHARACTER", "CHARSET", "CHECK", "COLLATE", "COLUMN", "COMMENT", "COMMIT", "CONSTRAINT", "CREATE", "CROSS", "CURRENT",
        "DATABASE", "DECLARE", "DEFAULT", "DESC", "DISTINCT", "DIV", "DO", "DROP", "ELSE", "END", "ENGINE", "ESCAPE", "EXCEPT",
        "EXISTS", "EXPLAIN", "FALSE", "FETCH", "FIRST", "FOLLOWING", "FOR", "FOREIGN", "FROM", "FULL", "FUNCTION", "GRANT",
        "GROUP", "HAVING", "ILIKE", "IN", "INDEX", "INNER", "INSERT", "INTERSECT", "INTERVAL", "INTO", "IS", "JOIN", "KEY",
        "LANGUAGE", "LAST", "LATERAL", "LEFT", "LIKE", "LIMIT", "LOCK", "MINUS", "MOD", "NATURAL", "NEXT", "NOT", "NOTHING",
        "NULL", "NULLS", "OF", "OFFSET", "ON", "ONLY", "OR", "ORDER", "OUTER", "OVER", "PARTITION", "PRECEDING", "PRIMARY",
        "PROCEDURE", "RANGE", "RECURSIVE", "REFERENCES", "REGEXP", "RESTRICT", "RETURNING", "RETURNS", "REVOKE", "RIGHT",
        "RLIKE", "ROLLBACK", "ROW", "ROWS", "SCHEMA", "SELECT", "SEQUENCE", "SET", "SHARE", "SHOW", "SIMILAR", "SOME", "TABLE",
        "TEMPORARY", "THEN", "TO", "TOP", "TRANSACTION", "TRIGGER", "TRUE", "TRUNCATE", "UNBOUNDED", "UNION", "UNIQUE",
        "UNSIGNED", "UPDATE", "USE", "USING", "VALUES", "VIEW", "WHEN", "WHERE", "WINDOW", "WITH", "XOR", "IGNORE", "DUPLICATE",
        "CONFLICT", "EXCLUDED", "MATERIALIZED", "REPLACE", "TEMP", "EACH", "BEFORE", "AFTER", "INSTEAD", "RETURN", "WHILE",
        "LOOP", "REPEAT", "UNTIL", "LEAVE", "ITERATE", "ELSEIF", "ELSIF", "EXCEPTION", "RAISE", "PERFORM", "EXECUTE", "DEFINER",
        "INVOKER", "SECURITY", "DETERMINISTIC", "READS", "MODIFIES", "SQL", "DATA", "CONTAINS", "IMMUTABLE", "STABLE", "VOLATILE",
        "OR REPLACE", "EVENT", "SCHEDULE", "EVERY", "AT", "ENABLE", "DISABLE", "PACKAGE", "BODY", "TYPE", "CURSOR", "OPEN",
        "CLOSE", "HANDLER", "CONTINUE", "EXIT", "SQLSTATE", "SQLEXCEPTION", "SQLWARNING", "FOUND", "OUT", "INOUT"
    };

    /// <summary>作为关键字出现时后面的括号与它之间留空格；其余词（函数名、类型名）紧贴括号。</summary>
    private static bool KeywordBeforeParen(string upper) =>
        (Keywords.Contains(upper) || Clauses.Contains(upper) || upper.Contains(' '))
        && upper is not ("REPLACE" or "LEFT" or "RIGHT" or "VALUES" or "INSERT" or "TRUNCATE" or "CHARACTER" or "CHARSET" or "MOD" or "DATABASE" or "SCHEMA" or "USER");

    private static bool IsKeyword(Tok t) => t.Kind == K.Word && (Keywords.Contains(t.Upper) || Clauses.Contains(t.Upper) || SetOperations.Contains(t.Upper) || t.Upper.Contains(' '));

    private static readonly HashSet<string> BlockObjects = new(StringComparer.Ordinal) { "PROCEDURE", "FUNCTION", "TRIGGER", "EVENT", "PACKAGE" };

    // ================= 排版 =================

    private string FormatStatement(string text)
    {
        var tokens = Tokenize(text);
        if (tokens.Count == 0) return text;

        // 过程体：只把关键字转大写，保留原有排版
        var words = tokens.Where(t => t.Kind == K.Word).Take(6).Select(t => t.Upper).ToList();
        if (words.Count > 0 && (words[0] == "CREATE" && words.Skip(1).Any(w => BlockObjects.Contains(w))
                                || words[0] is "BEGIN" or "DECLARE" && tokens.Count(t => t.Kind == K.Word && t.Upper == "END") > 0 && tokens.Any(t => t.Text == ";")
                                || words[0] == "DO" && tokens.Any(t => t.Kind == K.String && t.Text.StartsWith('$'))))
            return UppercaseOnly(text, tokens);

        var w = new Writer(_indentUnit);
        var isCreateTable = words.Count >= 2 && words[0] == "CREATE" && words.Take(4).Any(x => x is "TABLE" or "CREATE TABLE" or "CREATE TEMPORARY TABLE") || words.Count > 0 && words[0] is "CREATE TABLE" or "CREATE TEMPORARY TABLE";
        Emit(w, tokens, 0, tokens.Count, isCreateTable);
        return w.ToString().Trim();
    }

    private static string UppercaseOnly(string text, List<Tok> tokens)
    {
        // 逐个定位原文里的词，只替换关键字的大小写，空白和换行一概不动
        var sb = new StringBuilder(text);
        var pos = 0;
        foreach (var t in tokens)
        {
            var idx = text.IndexOf(t.Text, pos, StringComparison.Ordinal);
            if (idx < 0) continue;
            if (IsKeyword(t)) sb.Remove(idx, t.Text.Length).Insert(idx, t.Upper);
            pos = idx + t.Text.Length;
        }
        return sb.ToString();
    }

    private enum Level { Top, Block }

    private sealed class Writer(string unit)
    {
        private readonly StringBuilder _sb = new();
        public readonly List<Level> Indent = new();

        public bool AtLineStart { get; private set; } = true;

        /// <summary>换行并按当前层级缩进；已经在行首时只重新缩进，不产生空行。</summary>
        public void NewLine()
        {
            TrimEnd();
            if (_sb.Length > 0 && _sb[^1] != '\n') _sb.Append('\n');
            for (var i = 0; i < Indent.Count; i++) _sb.Append(unit);
            AtLineStart = true;
        }

        public void Write(string text, bool space)
        {
            if (space && !AtLineStart && _sb.Length > 0 && _sb[^1] != ' ') _sb.Append(' ');
            _sb.Append(text);
            AtLineStart = false;
        }

        public void TrimEnd()
        {
            while (_sb.Length > 0 && _sb[^1] is ' ' or '\t') _sb.Length--;
        }

        public char Last => _sb.Length > 0 ? _sb[^1] : '\0';

        public void IncreaseTop() => Indent.Add(Level.Top);
        public void DecreaseTop()
        {
            if (Indent.Count > 0 && Indent[^1] == Level.Top) Indent.RemoveAt(Indent.Count - 1);
        }
        public void IncreaseBlock() => Indent.Add(Level.Block);
        public void DecreaseBlock()
        {
            while (Indent.Count > 0)
            {
                var last = Indent[^1];
                Indent.RemoveAt(Indent.Count - 1);
                if (last == Level.Block) break;
            }
        }

        public override string ToString() => _sb.ToString();
    }

    /// <summary>排版 tokens[from..to)。inlineMode 为真时整段写在一行（行内括号）。</summary>
    private void Emit(Writer w, List<Tok> tokens, int from, int to, bool isCreateTable, bool inlineMode = false, int parenDepth = 0)
    {
        string? clause = null;          // 当前所在子句
        var clauseItemCount = 0;        // 子句内已写的 token 数，INSERT INTO t (…) 判断「表名后的括号」
        var betweenPending = false;
        var caseDepth = 0;
        var glue = false;               // 下一个 token 紧贴前一个（一元负号、:: 之后）

        for (var i = from; i < to; i++)
        {
            var t = tokens[i];
            var prev = i > 0 ? tokens[i - 1] : null;
            var up = t.Upper;

            switch (t.Kind)
            {
                case K.LineComment:
                    if (inlineMode) { w.Write(t.Text, true); continue; }
                    if (t.NewlineBefore && !w.AtLineStart) w.NewLine();
                    w.Write(t.Text, true);
                    w.NewLine();
                    continue;

                case K.BlockComment:
                    if (t.NewlineBefore && !inlineMode && !w.AtLineStart) w.NewLine();
                    w.Write(t.Text, true);
                    if (t.Text.Contains('\n') && !inlineMode) w.NewLine();
                    continue;

                case K.Comma:
                    w.TrimEnd();
                    w.Write(",", false);
                    // LIMIT 10, 20 的逗号不换行
                    if (!inlineMode && clause != "LIMIT") w.NewLine();
                    continue;

                case K.Dot:
                    w.TrimEnd();
                    w.Write(".", false);
                    continue;

                case K.Open:
                {
                    var close = MatchingClose(tokens, i, to);
                    var forceInline = prev is { Kind: K.Word } && prev.Upper == "OVER";
                    var block = !inlineMode && !forceInline &&
                                (ContainsStructure(tokens, i + 1, close) || isCreateTable && parenDepth == 0 && clause is null);
                    // 函数名、类型名紧贴括号；关键字（IN、AS、VALUES 所在子句开头…）、INSERT INTO t (…) 的表名后留空格
                    var tight = prev is not null && (prev.Kind is K.Word or K.QuotedIdent && !(prev.Kind == K.Word && KeywordBeforeParen(prev.Upper))
                                                     && !(clause is "INSERT INTO" or "INSERT IGNORE INTO" or "REPLACE INTO" && clauseItemCount <= 3)
                                                     && !(isCreateTable && parenDepth == 0 && clause is null)
                                                     || prev.Kind is K.Close or K.Variable);
                    if (prev is { Kind: K.Dot or K.Open } || w.AtLineStart || glue) tight = true;
                    glue = false;
                    if (tight && !w.AtLineStart) w.TrimEnd();
                    w.Write("(", !tight);
                    if (block)
                    {
                        w.IncreaseBlock();
                        w.NewLine();
                        Emit(w, tokens, i + 1, close, isCreateTable, false, parenDepth + 1);
                        w.DecreaseBlock();
                        w.NewLine();
                        w.Write(")", false);
                    }
                    else
                    {
                        Emit(w, tokens, i + 1, close, isCreateTable, true, parenDepth + 1);
                        w.TrimEnd();
                        w.Write(")", false);
                    }
                    clauseItemCount++;
                    i = close;
                    continue;
                }

                case K.Close:
                    // 不成对的右括号，原样写
                    w.TrimEnd();
                    w.Write(")", false);
                    continue;

                case K.Operator:
                {
                    if (t.Text == "::") { w.TrimEnd(); w.Write("::", false); glue = true; continue; }
                    if (t.Text == "*" && prev is { Kind: K.Dot }) { w.Write("*", false); continue; }
                    // 一元负号 / 正号：紧贴后面的操作数
                    var unary = t.Text is "-" or "+" or "~"
                                && (prev is null || prev.Kind is K.Operator or K.Open or K.Comma
                                    || prev.Kind == K.Word && IsKeyword(prev) && prev.Upper is not ("END" or "NULL" or "TRUE" or "FALSE"));
                    w.Write(t.Text, !glue && SpaceBefore(prev));
                    glue = unary;
                    clauseItemCount++;
                    continue;
                }
            }

            // ---- 词 / 字面量 ----
            var space = !glue && SpaceBefore(prev);
            glue = false;
            if (t.Kind != K.Word || !IsKeyword(t))
            {
                EmitAtom(w, t, space);
                clauseItemCount++;
                continue;
            }

            if (inlineMode)
            {
                EmitAtom(w, t, space);
                continue;
            }

            if (SetOperations.Contains(up))
            {
                w.DecreaseTop();
                w.NewLine();
                w.Write(up, false);
                w.NewLine();
                clause = null;
                continue;
            }

            if (Clauses.Contains(up) && caseDepth == 0)
            {
                w.DecreaseTop();
                w.NewLine();
                w.Write(up, false);
                w.IncreaseTop();
                w.NewLine();
                clause = up;
                clauseItemCount = 0;
                continue;
            }

            switch (up)
            {
                case "AND" or "OR" or "XOR" when betweenPending && up == "AND":
                    betweenPending = false;
                    EmitAtom(w, t, true);
                    continue;
                case "AND" or "OR" or "XOR":
                    w.NewLine();
                    w.Write(up, false);
                    continue;
                case "BETWEEN" or "NOT BETWEEN":
                    betweenPending = true;
                    EmitAtom(w, t, true);
                    continue;
                case "CASE":
                    caseDepth++;
                    EmitAtom(w, t, space);
                    w.IncreaseBlock();
                    continue;
                case "WHEN" or "ELSE" when caseDepth > 0:
                    w.NewLine();
                    w.Write(up, false);
                    continue;
                case "END" when caseDepth > 0:
                    caseDepth--;
                    w.DecreaseBlock();
                    w.NewLine();
                    w.Write(up, false);
                    continue;
            }

            if (up.EndsWith("JOIN") || up is "CROSS APPLY" or "OUTER APPLY" || up == "STRAIGHT_JOIN")
            {
                w.NewLine();
                w.Write(up, false);
                continue;
            }

            EmitAtom(w, t, space);
            clauseItemCount++;
        }
    }

    private static bool SpaceBefore(Tok? prev) => prev is null || prev.Kind is not (K.Open or K.Dot) && !(prev.Kind == K.Operator && prev.Text == "::");

    private static void EmitAtom(Writer w, Tok t, bool space)
    {
        var text = IsKeyword(t) ? t.Upper : t.Text;
        w.Write(text, space);
    }

    private static int MatchingClose(List<Tok> tokens, int open, int to)
    {
        var depth = 0;
        for (var i = open; i < to; i++)
        {
            if (tokens[i].Kind == K.Open) depth++;
            else if (tokens[i].Kind == K.Close && --depth == 0) return i;
        }
        return to;   // 括号没闭合：吃到结尾
    }

    /// <summary>括号里有子查询 / 子句关键字 / CASE / 行注释时要展开。</summary>
    private static bool ContainsStructure(List<Tok> tokens, int from, int to)
    {
        for (var i = from; i < to && i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Kind == K.LineComment) return true;
            if (t.Kind != K.Word) continue;
            if (Clauses.Contains(t.Upper) && t.Upper is not ("SET" or "VALUES" or "UPDATE" or "DELETE") || SetOperations.Contains(t.Upper) || t.Upper == "CASE")
                return true;
        }
        return false;
    }
}
