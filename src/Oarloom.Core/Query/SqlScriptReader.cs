using System.Text;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Query;

/// <summary>脚本里拆出的一条语句。Start / End 是在整段脚本里的字符位置（End 不含），Line 是起始行号（从 1 开始）。</summary>
public sealed record SqlStatement(string Text, long Start, long End, int Line);

/// <summary>各引擎脚本的词法差异。</summary>
public sealed class SqlDialect
{
    /// <summary>字符串里反斜杠是转义符（MySQL 默认如此；PG 只有 E'' 里才是，按标准字符串处理）。</summary>
    public bool BackslashEscapes { get; init; }
    /// <summary># 开头的行注释（MySQL）。</summary>
    public bool HashComments { get; init; }
    /// <summary>$$ / $tag$ 美元引号（PG 系函数体）。</summary>
    public bool DollarQuotes { get; init; }
    /// <summary>支持 mysql 客户端的 DELIMITER 指令。</summary>
    public bool DelimiterDirective { get; init; }
    /// <summary>CREATE 后出现这些词的语句是过程体，里面的分号不算语句结束，直到 BEGIN…END 配平。</summary>
    public IReadOnlySet<string> BlockObjects { get; init; } = new HashSet<string>();
    /// <summary>过程体在 BEGIN 前还有带分号的声明段（达梦 / Oracle 风格），BEGIN 出现前的分号也不结束语句。</summary>
    public bool DeclareBeforeBegin { get; init; }
    /// <summary>单独一行的 / 结束语句（达梦 DIsql 习惯）。</summary>
    public bool SlashTerminator { get; init; }

    public static readonly SqlDialect Generic = new();

    public static SqlDialect For(DbEngine engine) => engine switch
    {
        DbEngine.MySql => new SqlDialect
        {
            BackslashEscapes = true, HashComments = true, DelimiterDirective = true,
            BlockObjects = new HashSet<string> { "PROCEDURE", "FUNCTION", "TRIGGER", "EVENT" }
        },
        DbEngine.PostgreSql or DbEngine.Kingbase => new SqlDialect { DollarQuotes = true },
        DbEngine.Dameng => new SqlDialect
        {
            BlockObjects = new HashSet<string> { "PROCEDURE", "FUNCTION", "TRIGGER", "PACKAGE", "TYPE" },
            DeclareBeforeBegin = true, SlashTerminator = true
        },
        DbEngine.Sqlite => new SqlDialect { BlockObjects = new HashSet<string> { "TRIGGER" } },
        _ => Generic
    };
}

/// <summary>
/// 流式拆分 SQL 脚本，逐条返回语句，几百 MB 的 SQL 文件也只占一条语句的内存。
///
/// 识别：单引号 / 双引号 / 反引号字面量、-- 和 /* */ 注释（MySQL 还有 #）、PG 的 $tag$ 美元引号、
/// MySQL 的 DELIMITER 指令、存储过程 / 触发器里 BEGIN…END 包住的分号、达梦单独一行的 /。
/// 只含注释的片段不算语句。
/// </summary>
public sealed class SqlScriptReader : IDisposable
{
    private readonly TextReader _reader;
    private readonly SqlDialect _dialect;
    private readonly char[] _buf = new char[1 << 16];
    private int _len, _pos;
    private long _consumed;     // _buf[0] 在整个脚本里的位置
    private int _line = 1;
    private string _delimiter = ";";

    public SqlScriptReader(TextReader reader, SqlDialect? dialect = null)
    {
        _reader = reader;
        _dialect = dialect ?? SqlDialect.Generic;
    }

    /// <summary>当前生效的语句分隔符（DELIMITER 指令会改它）。</summary>
    public string Delimiter => _delimiter;

    /// <summary>已读到的字符数，读文件时用来算进度。</summary>
    public long Position => _consumed + _pos;

    public static List<SqlStatement> Split(string script, SqlDialect? dialect = null)
    {
        using var r = new SqlScriptReader(new StringReader(script), dialect);
        var list = new List<SqlStatement>();
        while (r.Next() is { } s) list.Add(s);
        return list;
    }

    // ---------------- 缓冲 ----------------

    /// <summary>保证缓冲里从 _pos 起至少有 n 个字符（到文件尾则尽量多），返回实际可用数。</summary>
    private int Ensure(int n)
    {
        if (_len - _pos >= n) return _len - _pos;
        if (_pos > 0)
        {
            Array.Copy(_buf, _pos, _buf, 0, _len - _pos);
            _consumed += _pos;
            _len -= _pos;
            _pos = 0;
        }
        while (_len < n)
        {
            var read = _reader.Read(_buf, _len, _buf.Length - _len);
            if (read <= 0) break;
            _len += read;
        }
        return _len - _pos;
    }

    private int Peek(int offset = 0) => Ensure(offset + 1) > offset ? _buf[_pos + offset] : -1;

    private bool LookingAt(string s, bool ignoreCase = false)
    {
        if (Ensure(s.Length) < s.Length) return false;
        for (var i = 0; i < s.Length; i++)
        {
            var a = _buf[_pos + i];
            var b = s[i];
            if (a != b && !(ignoreCase && char.ToUpperInvariant(a) == char.ToUpperInvariant(b))) return false;
        }
        return true;
    }

    // ---------------- 语句状态 ----------------

    private readonly StringBuilder _sb = new();
    private long _start = -1;
    private int _startLine;
    private bool _hasCode;
    private bool _lineHasCode;          // 本行（在当前语句里）是否已有非空白内容：判断 DELIMITER、/ 是否位于行首
    private readonly List<string> _words = new();
    private readonly StringBuilder _word = new();
    private int _depth;
    private bool _seenBegin;
    private string? _prevWord;

    private void Take()
    {
        var ch = _buf[_pos++];
        if (_start < 0 && !char.IsWhiteSpace(ch)) { _start = Position - 1; _startLine = _line; }
        if (_start >= 0) _sb.Append(ch);
        if (ch == '\n') { _line++; _lineHasCode = false; }
        else if (!char.IsWhiteSpace(ch)) _lineHasCode = true;
    }

    private void TakeCode()
    {
        _hasCode = true;
        Take();
    }

    private void Reset()
    {
        _sb.Clear();
        _start = -1;
        _hasCode = false;
        _words.Clear();
        _word.Clear();
        _depth = 0;
        _seenBegin = false;
        _prevWord = null;
    }

    private SqlStatement? Emit(long end)
    {
        EndWord();
        SqlStatement? result = null;
        if (_hasCode)
        {
            var text = _sb.ToString().TrimEnd();
            result = new SqlStatement(text, _start, end, _startLine);
        }
        Reset();
        return result;
    }

    private void EndWord()
    {
        if (_word.Length == 0) return;
        var w = _word.ToString().ToUpperInvariant();
        _word.Clear();
        if (_words.Count < 12) _words.Add(w);

        if (!InBlockStatement()) { _prevWord = w; return; }
        switch (w)
        {
            case "BEGIN":
                _depth++; _seenBegin = true; break;
            case "CASE":
                // END CASE 的 CASE 是收尾，不是新开一层
                if (_prevWord != "END") _depth++;
                break;
            case "END":
                _depth--; break;
            case "IF" or "LOOP" or "WHILE" or "REPEAT" or "FOR" when _prevWord == "END":
                // END IF / END LOOP：这些结构开头没有计数，结尾的 END 也不该减
                _depth++; break;
        }
        _prevWord = w;
    }

    /// <summary>当前语句是否是过程体（分号不能直接结束）。只在默认分隔符下生效，用了 DELIMITER 就完全交给用户。</summary>
    private bool InBlockStatement()
    {
        if (_delimiter != ";" || _words.Count == 0) return false;
        if (_dialect.DeclareBeforeBegin && _words[0] is "DECLARE" or "BEGIN") return true;
        if (_words[0] != "CREATE" || _dialect.BlockObjects.Count == 0) return false;
        // 对象类型紧跟在 CREATE [OR REPLACE] [DEFINER=user@host] 之后；表名、列名里出现 trigger / type 之类的词不算
        var definer = false;
        for (var i = 1; i < _words.Count; i++)
        {
            var w = _words[i];
            if (CreateModifiers.Contains(w)) continue;
            if (w == "DEFINER") { definer = true; continue; }
            if (_dialect.BlockObjects.Contains(w)) return true;
            if (definer && !OtherObjects.Contains(w)) continue;   // DEFINER 后面的用户名、主机名
            return false;
        }
        return false;
    }

    private static readonly HashSet<string> CreateModifiers = new()
    {
        "OR", "REPLACE", "TEMP", "TEMPORARY", "EDITIONABLE", "NONEDITIONABLE", "AGGREGATE", "SQL", "SECURITY", "INVOKER"
    };

    private static readonly HashSet<string> OtherObjects = new()
    {
        "TABLE", "VIEW", "INDEX", "UNIQUE", "SEQUENCE", "SCHEMA", "DATABASE", "USER", "ROLE", "SYNONYM", "ALGORITHM"
    };

    /// <summary>遇到分号时语句能否结束。</summary>
    private bool CanTerminateAtSemicolon()
    {
        if (!InBlockStatement()) return true;
        if (_seenBegin) return _depth <= 0;
        // MySQL 不带 BEGIN 的单语句过程体（CREATE TRIGGER … SET NEW.x = 1;）直接结束；达梦 BEGIN 前是声明段
        return !_dialect.DeclareBeforeBegin;
    }

    /// <summary>读下一条语句；脚本读完返回 null。</summary>
    public SqlStatement? Next()
    {
        while (true)
        {
            var c = Peek();
            if (c < 0)
            {
                var tail = Emit(Position);
                if (tail is not null) return tail;
                return null;
            }
            var ch = (char)c;

            // DELIMITER 指令：只能出现在语句开头的行首
            if (_dialect.DelimiterDirective && !_hasCode && !_lineHasCode && (ch == 'D' || ch == 'd') && LookingAt("DELIMITER", true)
                && Peek(9) is ' ' or '\t')
            {
                ReadDelimiterDirective();
                continue;
            }

            // 达梦：单独一行的 /
            if (_dialect.SlashTerminator && ch == '/' && !_lineHasCode && Peek(1) is -1 or '\n' or '\r' or ' ' or '\t' && RestOfLineBlank(1))
            {
                var end = Position;
                _pos++;
                var s = Emit(end);
                SkipLine();
                if (s is not null) return s;
                continue;
            }

            // 自定义分隔符（DELIMITER $$ 之后）
            if (_delimiter != ";" && ch == _delimiter[0] && LookingAt(_delimiter))
            {
                var end = Position;
                EndWord();
                _pos += _delimiter.Length;
                var s = Emit(end);
                if (s is not null) return s;
                continue;
            }

            if (ch is '\'' or '"' or '`')
            {
                EndWord();
                ReadQuoted(ch);
                continue;
            }

            if (ch == '-' && Peek(1) == '-')
            {
                EndWord();
                ReadLineComment();
                continue;
            }

            if (ch == '#' && _dialect.HashComments)
            {
                EndWord();
                ReadLineComment();
                continue;
            }

            if (ch == '/' && Peek(1) == '*')
            {
                EndWord();
                ReadBlockComment();
                continue;
            }

            if (ch == '$' && _dialect.DollarQuotes && _word.Length == 0 && TryReadDollarQuote())
                continue;

            if (ch == ';' && _delimiter == ";")
            {
                EndWord();
                if (CanTerminateAtSemicolon())
                {
                    // 达梦 / Oracle 风格的过程体以「END;」结尾，分号是语法的一部分，要留着
                    var keep = _dialect.DeclareBeforeBegin && InBlockStatement();
                    if (keep) TakeCode();
                    var end = Position;
                    if (!keep) _pos++;
                    var s = Emit(end);
                    if (s is not null) return s;
                    continue;
                }
                TakeCode();
                continue;
            }

            if (char.IsLetterOrDigit(ch) || ch == '_')
            {
                _word.Append(ch);
                TakeCode();
                continue;
            }

            EndWord();
            if (char.IsWhiteSpace(ch)) Take();
            else TakeCode();
        }
    }

    private bool RestOfLineBlank(int from)
    {
        for (var i = from; ; i++)
        {
            var c = Peek(i);
            if (c is -1 or '\n') return true;
            if (!char.IsWhiteSpace((char)c)) return false;
        }
    }

    private void SkipLine()
    {
        while (Peek() is var c && c >= 0)
        {
            _pos++;
            if (c == '\n') { _line++; _lineHasCode = false; break; }
        }
    }

    private void ReadDelimiterDirective()
    {
        // 指令之前的空白不属于任何语句
        _pos += 9;
        var sb = new StringBuilder();
        while (Peek() is var c && c >= 0 && c != '\n') { sb.Append((char)c); _pos++; }
        var d = sb.ToString().Trim();
        if (d.Length > 0) _delimiter = d;
        Reset();
    }

    private void ReadQuoted(char quote)
    {
        TakeCode();
        while (Peek() is var c && c >= 0)
        {
            if (c == '\\' && _dialect.BackslashEscapes && quote != '`')
            {
                Take();
                if (Peek() >= 0) Take();
                continue;
            }
            Take();
            if (c == quote)
            {
                if (Peek() == quote) { Take(); continue; }   // 连续两个引号是转义
                return;
            }
        }
    }

    private void ReadLineComment()
    {
        while (Peek() is var c && c >= 0 && c != '\n')
        {
            // 注释不改变「行首」判断，否则 -- 注释之后的 DELIMITER 行会被误判
            var had = _lineHasCode;
            Take();
            _lineHasCode = had;
        }
    }

    private void ReadBlockComment()
    {
        Take(); Take();
        while (Peek() is var c && c >= 0)
        {
            if (c == '*' && Peek(1) == '/') { Take(); Take(); return; }
            Take();
        }
    }

    /// <summary>$tag$ … $tag$，tag 可为空。$1 这种位置参数不是美元引号。</summary>
    private bool TryReadDollarQuote()
    {
        var i = 1;
        while (Peek(i) is var c && c >= 0 && (char.IsLetterOrDigit((char)c) || c == '_'))
        {
            if (i == 1 && char.IsDigit((char)c)) return false;
            i++;
        }
        if (Peek(i) != '$') return false;
        var tag = new string(_buf, _pos, i + 1);
        for (var k = 0; k <= i; k++) TakeCode();
        while (Peek() >= 0)
        {
            if (Peek() == '$' && LookingAt(tag))
            {
                for (var k = 0; k < tag.Length; k++) Take();
                return true;
            }
            Take();
        }
        return true;
    }

    public void Dispose() => _reader.Dispose();
}
