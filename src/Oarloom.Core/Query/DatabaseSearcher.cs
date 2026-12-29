using System.Data.Common;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Query;

public enum SearchMatch { Contains, Exact, StartsWith }

public sealed class DatabaseSearchOptions
{
    public string Text { get; set; } = "";
    public SearchMatch Match { get; set; } = SearchMatch.Contains;
    public bool CaseSensitive { get; set; }
    /// <summary>true 找数据（表里的记录），false 找结构（表、视图、字段、函数的名字和注释）。</summary>
    public bool SearchData { get; set; } = true;
}

/// <summary>
/// 查找结果的一项。数据查找时 Where 是能直接放进表数据页筛选的条件，Count 是匹配的记录数；
/// 结构查找时 Kind 是对象类型，Detail 说明匹配在哪里（字段名 / 注释）。
/// </summary>
public sealed record SearchHit(string? Schema, string Table, string Kind, string Detail, long Count, string? Where);

/// <summary>
/// 在数据库中查找（工具 → 在数据库中查找）。
/// 数据：逐表拼 WHERE（各字段转文本后 LIKE，或等于），先 COUNT 出匹配的记录数；二进制、大对象字段跳过。
/// 结构：比对表名、视图名、表注释、字段名、字段注释、函数 / 过程名。
/// 一张表出错（权限不足等）只记在这张表上，不中断整个查找。
/// </summary>
public static class DatabaseSearcher
{
    public static string BuildCondition(IDbDriver driver, IEnumerable<ColumnInfo> columns, DatabaseSearchOptions options)
    {
        var text = options.CaseSensitive ? options.Text : options.Text.ToLowerInvariant();
        var escaped = text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        var pattern = options.Match switch
        {
            SearchMatch.Exact => text,
            SearchMatch.StartsWith => escaped + "%",
            _ => "%" + escaped + "%"
        };
        var literal = driver.QuoteLiteral(pattern);
        var parts = new List<string>();
        foreach (var c in columns.Where(c => Searchable(c.DataType)))
        {
            var expr = driver.AsText(driver.QuoteIdentifier(c.Name));
            if (!options.CaseSensitive) expr = $"LOWER({expr})";
            parts.Add(options.Match == SearchMatch.Exact
                ? $"{expr} = {literal}"
                : $"{expr} LIKE {literal}{Escape(driver)}");
        }
        return string.Join(" OR ", parts);
    }

    /// <summary>LIKE 的转义字符：MySQL 默认就是反斜杠（字面量里已写成两个），其余引擎显式声明。</summary>
    private static string Escape(IDbDriver driver) => driver.Engine == DbEngine.MySql ? "" : " ESCAPE '\\'";

    private static bool Searchable(string type)
    {
        var t = type.ToLowerInvariant();
        return !(t.Contains("blob") || t.Contains("binary") || t.Contains("bytea") || t.Contains("image") || t.Contains("geometry")
                 || t.Contains("point") || t.Contains("polygon") || t is "bfile" or "raw" || t.StartsWith("bit"));
    }

    public static async Task<SearchHit?> SearchTableAsync(IDbDriver driver, DbConnection conn, string database, string? schema,
        TableInfo table, DatabaseSearchOptions options, CancellationToken ct = default)
    {
        var def = await driver.DescribeTableAsync(conn, database, schema, table.Name, ct);
        var where = BuildCondition(driver, def.Columns, options);
        if (where.Length == 0) return null;
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {driver.QualifiedName(schema, table.Name)} WHERE {where}";
        cmd.CommandTimeout = 300;
        var count = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
        if (count == 0) return null;
        var kind = table.Kind.Contains("VIEW", StringComparison.OrdinalIgnoreCase) ? "视图" : "表";
        return new SearchHit(schema, table.Name, kind, $"{count:N0} 条记录", count, where);
    }

    public static async Task<IReadOnlyList<SearchHit>> SearchStructureAsync(IDbDriver driver, DbConnection conn, string database, string? schema,
        IReadOnlyList<TableInfo> tables, DatabaseSearchOptions options, Func<string, bool>? onTable = null, CancellationToken ct = default)
    {
        var hits = new List<SearchHit>();
        bool Matches(string? s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            var cmp = options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return options.Match switch
            {
                SearchMatch.Exact => string.Equals(s, options.Text, cmp),
                SearchMatch.StartsWith => s.StartsWith(options.Text, cmp),
                _ => s.Contains(options.Text, cmp)
            };
        }

        foreach (var t in tables)
        {
            ct.ThrowIfCancellationRequested();
            if (onTable?.Invoke(t.Name) == false) break;
            var kind = t.Kind.Contains("VIEW", StringComparison.OrdinalIgnoreCase) ? "视图" : "表";
            if (Matches(t.Name)) hits.Add(new SearchHit(schema, t.Name, kind, $"{kind}名", 0, null));
            if (Matches(t.Comment)) hits.Add(new SearchHit(schema, t.Name, kind, $"{kind}注释：{t.Comment}", 0, null));
            TableDefinition def;
            try { def = await driver.DescribeTableAsync(conn, database, schema, t.Name, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { continue; }
            foreach (var c in def.Columns)
            {
                if (Matches(c.Name)) hits.Add(new SearchHit(schema, t.Name, "字段", $"{c.Name}  {c.DataType}", 0, null));
                else if (Matches(c.Comment)) hits.Add(new SearchHit(schema, t.Name, "字段", $"{c.Name} 的注释：{c.Comment}", 0, null));
            }
        }
        foreach (var r in await driver.ListRoutinesAsync(conn, database, schema, ct))
            if (Matches(r.Name))
                hits.Add(new SearchHit(schema, r.Name, r.Kind.Contains("PROC", StringComparison.OrdinalIgnoreCase) ? "过程" : "函数", "名称", 0, null));
        return hits;
    }
}
