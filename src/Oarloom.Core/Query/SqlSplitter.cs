namespace Oarloom.Core.Query;

/// <summary>
/// 把编辑器里的一段脚本拆成可单独执行的语句（具体规则见 <see cref="SqlScriptReader"/>）。
/// </summary>
public static class SqlSplitter
{
    public static List<string> Split(string script, SqlDialect? dialect = null) =>
        SqlScriptReader.Split(script, dialect).Select(s => s.Text).ToList();

    /// <summary>粗判是否是会返回结果集的语句，用来决定是显示网格还是影响行数。</summary>
    public static bool ReturnsRows(string sql)
    {
        var s = sql.TrimStart();
        // 跳过前导注释
        while (s.StartsWith("--") || s.StartsWith("/*"))
        {
            var idx = s.StartsWith("--") ? s.IndexOf('\n') : s.IndexOf("*/", StringComparison.Ordinal) + 1;
            if (idx <= 0) break;
            s = s[(idx + 1)..].TrimStart();
        }
        return s.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("WITH", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("SHOW", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("EXPLAIN", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("DESC", StringComparison.OrdinalIgnoreCase);
    }
}
