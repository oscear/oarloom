using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Oarloom.App.Controls;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Query;

namespace Oarloom.App.ViewModels.Tabs;

/// <summary>
/// 网格右键「复制为」的公共实现，表数据页和查询结果共用。
/// 值取网格上当前看到的内容：改过的格用新值（按用户输入的文本），没改的用库里读出的原值。
/// </summary>
public static class GridCopy
{
    public static object? Value(GridRow row, int col)
    {
        if (row.IsEdited(col))
            return row.Edits[col] is { } text ? new StatementGenerator.SqlText(text) : null;
        if (row.State == RowState.New) return null;
        return col >= 0 && col < row.Cells.Length ? row.Cells[col] : null;
    }

    private static bool[] NumericFlags(IReadOnlyList<ResultColumn> columns, IReadOnlyList<int> cols) =>
        cols.Select(c => GridColumns.IsNumeric(columns[c].ClrType)).ToArray();

    public static string Insert(IDbDriver driver, string? schema, string table, IReadOnlyList<ResultColumn> columns,
        IEnumerable<GridRow> rows, IReadOnlyList<int> cols) =>
        StatementGenerator.BuildInserts(driver, schema, table,
            cols.Select(c => columns[c].Name).ToList(),
            rows.Select(r => cols.Select(c => Value(r, c)).ToArray()),
            NumericFlags(columns, cols));

    /// <summary>
    /// UPDATE：WHERE 用定位列（主键 → 唯一索引 → 全部可比较列）的原值，SET 选中的其余列；
    /// 只选了主键列时 SET 主键本身（改主键值的场景）。
    /// </summary>
    public static string Update(IDbDriver driver, string? schema, string table, IReadOnlyList<ResultColumn> columns,
        TableDefinition? definition, IEnumerable<GridRow> rows, IReadOnlyList<int> cols)
    {
        int[] keys = definition is not null
            ? RowChangeWriter.ResolveLocatorColumns(driver, columns, definition).Columns
            : Enumerable.Range(0, columns.Count).Where(i => columns[i].ClrType != typeof(byte[])).ToArray();
        var set = cols.Where(c => !keys.Contains(c)).ToList();
        if (set.Count == 0) set = cols.ToList();

        return StatementGenerator.BuildUpdates(driver, schema, table,
            set.Select(c => columns[c].Name).ToList(),
            keys.Select(c => columns[c].Name).ToList(),
            rows.Where(r => r.State != RowState.New)
                .Select(r => (set.Select(c => Value(r, c)).ToArray(), keys.Select(k => k < r.Cells.Length ? r.Cells[k] : null).ToArray())),
            NumericFlags(columns, set), NumericFlags(columns, keys));
    }

    /// <summary>制表符分隔值：header 带字段名行，data 带数据行。NULL 复制成空串。</summary>
    public static string TabSeparated(IReadOnlyList<ResultColumn> columns, IEnumerable<GridRow> rows, IReadOnlyList<int> cols, bool header, bool data) =>
        StatementGenerator.BuildTabSeparated(
            header ? cols.Select(c => columns[c].Name).ToList() : null,
            data ? rows.Select(r => (IReadOnlyList<string?>)cols.Select(c => r.IsNull(c) ? null : r[c]).ToList()) : Array.Empty<IReadOnlyList<string?>>());

    /// <summary>从单表查询里猜出表名（查询结果复制为语句时用）；多表、子查询猜不出返回 null。</summary>
    public static (string? Schema, string Table)? GuessTable(string sql)
    {
        var m = Regex.Match(sql, @"^\s*SELECT\b[\s\S]*?\bFROM\s+((?:[`""\[]?[\w$]+[`""\]]?\.)?[`""\[]?[\w$]+[`""\]]?)(?:\s+(?:AS\s+)?\w+)?\s*(?:$|;|\bWHERE\b|\bORDER\b|\bLIMIT\b|\bGROUP\b)",
            RegexOptions.IgnoreCase);
        if (!m.Success || Regex.IsMatch(sql, @"\bJOIN\b|\bUNION\b", RegexOptions.IgnoreCase)) return null;
        var parts = m.Groups[1].Value.Split('.').Select(p => p.Trim('`', '"', '[', ']')).ToArray();
        return parts.Length == 2 ? (parts[0], parts[1]) : (null, parts[0]);
    }
}
