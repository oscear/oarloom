using System.Globalization;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Query;

/// <summary>筛选运算符，和筛选面板的选项一一对应。</summary>
public enum FilterOperator
{
    Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual,
    Contains, NotContains, BeginsWith, NotBeginsWith, EndsWith, NotEndsWith,
    IsNull, IsNotNull, IsEmpty, IsNotEmpty,
    Between, NotBetween, InList, NotInList
}

public static class FilterOperators
{
    public static string DisplayName(this FilterOperator op) => op switch
    {
        FilterOperator.Equal => "等于",
        FilterOperator.NotEqual => "不等于",
        FilterOperator.Less => "小于",
        FilterOperator.LessOrEqual => "小于或等于",
        FilterOperator.Greater => "大于",
        FilterOperator.GreaterOrEqual => "大于或等于",
        FilterOperator.Contains => "包含",
        FilterOperator.NotContains => "不包含",
        FilterOperator.BeginsWith => "开始以",
        FilterOperator.NotBeginsWith => "不是开始以",
        FilterOperator.EndsWith => "结束以",
        FilterOperator.NotEndsWith => "不是结束以",
        FilterOperator.IsNull => "是 null",
        FilterOperator.IsNotNull => "不是 null",
        FilterOperator.IsEmpty => "是空的",
        FilterOperator.IsNotEmpty => "不是空的",
        FilterOperator.Between => "介于",
        FilterOperator.NotBetween => "不介于",
        FilterOperator.InList => "在列表",
        FilterOperator.NotInList => "不在列表",
        _ => op.ToString()
    };

    /// <summary>该运算符需要几个值：0（是 null 等）、1、2（介于）。</summary>
    public static int ValueCount(this FilterOperator op) => op switch
    {
        FilterOperator.IsNull or FilterOperator.IsNotNull or FilterOperator.IsEmpty or FilterOperator.IsNotEmpty => 0,
        FilterOperator.Between or FilterOperator.NotBetween => 2,
        _ => 1
    };
}

/// <summary>筛选面板上的一行条件。Connector 是它和上一行之间的「并且 / 或者」，第一行忽略。</summary>
public sealed record FilterCondition(
    bool Enabled, bool OrWithPrevious, string Column, FilterOperator Operator, string Value, string Value2);

public sealed record SortItem(string Column, bool Descending);

/// <summary>
/// 把可视化的筛选条件和排序项转成 WHERE / ORDER BY 片段。
/// 值一律写成转义过的字面量（浏览语句是整段文本执行的），数值列上的数值不加引号，
/// 这样 MySQL 能走索引，PG 也不必做类型推断。
/// </summary>
public static class FilterBuilder
{
    public static string BuildWhere(IDbDriver driver, IReadOnlyList<ResultColumn> columns, IEnumerable<FilterCondition> conditions)
    {
        var parts = new List<string>();
        // 没填值的条件不生效（面板打开时默认给的那行空条件不应该变成 = ''）；要筛空字符串用「是空的」
        foreach (var c in conditions.Where(c => c.Enabled && !string.IsNullOrEmpty(c.Column)
                     && (c.Operator.ValueCount() == 0 || c.Value.Trim().Length > 0)
                     && (c.Operator.ValueCount() < 2 || c.Value2.Trim().Length > 0)))
        {
            var column = columns.FirstOrDefault(x => x.Name == c.Column);
            var expr = Build(driver, driver.QuoteIdentifier(c.Column), column?.ClrType, c);
            if (parts.Count > 0) parts.Add(c.OrWithPrevious ? "OR" : "AND");
            parts.Add(expr);
        }
        return string.Join(" ", parts);
    }

    public static string BuildOrderBy(IDbDriver driver, IEnumerable<SortItem> items) =>
        string.Join(", ", items.Where(i => !string.IsNullOrEmpty(i.Column))
            .Select(i => $"{driver.QuoteIdentifier(i.Column)}{(i.Descending ? " DESC" : " ASC")}"));

    private static string Build(IDbDriver d, string col, Type? clrType, FilterCondition c)
    {
        string V(string raw) => Literal(d, clrType, raw);
        string Like(string pattern) => d.QuoteLiteral(pattern);
        var text = d.AsText(col);

        return c.Operator switch
        {
            FilterOperator.Equal => $"{col} = {V(c.Value)}",
            FilterOperator.NotEqual => $"{col} <> {V(c.Value)}",
            FilterOperator.Less => $"{col} < {V(c.Value)}",
            FilterOperator.LessOrEqual => $"{col} <= {V(c.Value)}",
            FilterOperator.Greater => $"{col} > {V(c.Value)}",
            FilterOperator.GreaterOrEqual => $"{col} >= {V(c.Value)}",
            FilterOperator.Contains => $"{text} LIKE {Like($"%{c.Value}%")}",
            FilterOperator.NotContains => $"{text} NOT LIKE {Like($"%{c.Value}%")}",
            FilterOperator.BeginsWith => $"{text} LIKE {Like($"{c.Value}%")}",
            FilterOperator.NotBeginsWith => $"{text} NOT LIKE {Like($"{c.Value}%")}",
            FilterOperator.EndsWith => $"{text} LIKE {Like($"%{c.Value}")}",
            FilterOperator.NotEndsWith => $"{text} NOT LIKE {Like($"%{c.Value}")}",
            FilterOperator.IsNull => $"{col} IS NULL",
            FilterOperator.IsNotNull => $"{col} IS NOT NULL",
            FilterOperator.IsEmpty => $"{text} = ''",
            FilterOperator.IsNotEmpty => $"{text} <> ''",
            FilterOperator.Between => $"{col} BETWEEN {V(c.Value)} AND {V(c.Value2)}",
            FilterOperator.NotBetween => $"{col} NOT BETWEEN {V(c.Value)} AND {V(c.Value2)}",
            FilterOperator.InList => $"{col} IN ({string.Join(", ", SplitList(c.Value).Select(V))})",
            FilterOperator.NotInList => $"{col} NOT IN ({string.Join(", ", SplitList(c.Value).Select(V))})",
            _ => "1 = 1"
        };
    }

    /// <summary>「在列表」的值用逗号分隔；全空时给一个不可能匹配的占位，避免拼出 IN () 语法错误。</summary>
    private static IEnumerable<string> SplitList(string raw)
    {
        var items = raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return items.Length > 0 ? items : new[] { "" };
    }

    private static string Literal(IDbDriver d, Type? clrType, string raw)
    {
        var t = clrType is null ? null : Nullable.GetUnderlyingType(clrType) ?? clrType;
        var numeric = t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) || t == typeof(sbyte)
                      || t == typeof(uint) || t == typeof(ulong) || t == typeof(ushort)
                      || t == typeof(decimal) || t == typeof(double) || t == typeof(float);
        // 只有真是合法数字才裸写，否则按字符串转义——防止值里夹带 SQL
        return numeric && decimal.TryParse(raw.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var n)
            ? n.ToString(CultureInfo.InvariantCulture)
            : d.QuoteLiteral(raw);
    }
}
