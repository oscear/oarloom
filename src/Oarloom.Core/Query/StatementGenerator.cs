using System.Text;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Query;

/// <summary>
/// 网格右键「复制为」：把选中的记录写成 INSERT / UPDATE 语句或制表符分隔文本，格式与常见客户端一致。
/// 值一律写成字面量（不是参数），贴到任何客户端都能直接执行。
/// </summary>
public static class StatementGenerator
{
    /// <summary>
    /// 一行一条 INSERT。values[r][i] 对应 columns[i]；值是 <see cref="SqlText"/> 时表示用户输入的文本，
    /// 按列是否数值决定要不要加引号。
    /// </summary>
    public static string BuildInserts(IDbDriver driver, string? schema, string table,
        IReadOnlyList<string> columns, IEnumerable<object?[]> rows, IReadOnlyList<bool>? numeric = null)
    {
        var sb = new StringBuilder();
        var target = driver.QualifiedName(schema, table);
        var names = string.Join(", ", columns.Select(driver.QuoteIdentifier));
        foreach (var row in rows)
        {
            sb.Append("INSERT INTO ").Append(target).Append(" (").Append(names).Append(") VALUES (");
            for (var i = 0; i < columns.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(Literal(driver, row[i], numeric is not null && i < numeric.Count && numeric[i]));
            }
            sb.Append(");").Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// 一行一条 UPDATE：SET 选中的列，WHERE 用定位列（主键 / 唯一索引 / 全部列）的原值。
    /// </summary>
    public static string BuildUpdates(IDbDriver driver, string? schema, string table,
        IReadOnlyList<string> setColumns, IReadOnlyList<string> keyColumns,
        IEnumerable<(object?[] Set, object?[] Key)> rows,
        IReadOnlyList<bool>? setNumeric = null, IReadOnlyList<bool>? keyNumeric = null)
    {
        var sb = new StringBuilder();
        var target = driver.QualifiedName(schema, table);
        foreach (var (set, key) in rows)
        {
            sb.Append("UPDATE ").Append(target).Append(" SET ");
            for (var i = 0; i < setColumns.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(driver.QuoteIdentifier(setColumns[i])).Append(" = ")
                  .Append(Literal(driver, set[i], setNumeric is not null && i < setNumeric.Count && setNumeric[i]));
            }
            if (keyColumns.Count > 0)
            {
                sb.Append(" WHERE ");
                for (var i = 0; i < keyColumns.Count; i++)
                {
                    if (i > 0) sb.Append(" AND ");
                    sb.Append(driver.QuoteIdentifier(keyColumns[i]));
                    if (key[i] is null) sb.Append(" IS NULL");
                    else sb.Append(" = ").Append(Literal(driver, key[i], keyNumeric is not null && i < keyNumeric.Count && keyNumeric[i]));
                }
            }
            sb.Append(";\n");
        }
        return sb.ToString();
    }

    /// <summary>制表符分隔：可选首行字段名。值里的制表符、换行、引号按 Excel 规则加引号，粘回网格或 Excel 都能还原。</summary>
    public static string BuildTabSeparated(IReadOnlyList<string>? header, IEnumerable<IReadOnlyList<string?>> rows)
    {
        var sb = new StringBuilder();
        void Line(IEnumerable<string?> cells)
        {
            sb.Append(string.Join('\t', cells.Select(QuoteTsv)));
            sb.Append(Environment.NewLine);
        }
        if (header is not null) Line(header);
        foreach (var r in rows) Line(r);
        return sb.ToString();
    }

    private static string QuoteTsv(string? v)
    {
        if (v is null) return "";
        return v.IndexOfAny(['\t', '\n', '\r', '"']) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    /// <summary>
    /// 解析剪贴板里的制表符分隔文本（Excel 等工具复制出来的格式），支持引号包住的多行单元格。
    /// </summary>
    public static List<List<string>> ParseTabSeparated(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var i = 0;
        var atCellStart = true;
        while (i < text.Length)
        {
            var ch = text[i];
            if (atCellStart && ch == '"')
            {
                // 引号单元格：到配对的引号为止，"" 是转义
                i++;
                while (i < text.Length)
                {
                    if (text[i] == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i += 2; continue; }
                        i++;
                        break;
                    }
                    cell.Append(text[i++]);
                }
                atCellStart = false;
                continue;
            }
            atCellStart = false;
            if (ch == '\t') { row.Add(cell.ToString()); cell.Clear(); atCellStart = true; i++; continue; }
            if (ch is '\r' or '\n')
            {
                row.Add(cell.ToString()); cell.Clear();
                rows.Add(row); row = new List<string>();
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                i++;
                atCellStart = true;
                continue;
            }
            cell.Append(ch);
            i++;
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows;
    }

    /// <summary>用户在网格里输入的文本（不是从库里读出的原值）。</summary>
    public readonly record struct SqlText(string Value);

    private static string Literal(IDbDriver driver, object? value, bool numeric) => value switch
    {
        SqlText t when numeric && IsNumberText(t.Value) => t.Value.Trim(),
        SqlText t => driver.QuoteLiteral(t.Value),
        _ => driver.FormatLiteral(value)
    };

    private static bool IsNumberText(string s) =>
        decimal.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);
}
