using System.Text;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Drivers;

/// <summary>
/// 从元数据反向拼 CREATE TABLE，给那些没有 SHOW CREATE TABLE 的引擎（PG / 金仓 / 达梦兜底）用。
/// </summary>
public static class DdlWriter
{
    public static string ComposeCreateTable(IDbDriver drv, string? schema, string table, TableDefinition def)
    {
        var target = string.IsNullOrEmpty(schema)
            ? drv.QuoteIdentifier(table)
            : $"{drv.QuoteIdentifier(schema)}.{drv.QuoteIdentifier(table)}";

        var sb = new StringBuilder();

        // serial 列的默认值引用了序列，空库里要先有序列才能建表
        foreach (var seq in SequencesOf(def))
            sb.AppendLine($"CREATE SEQUENCE IF NOT EXISTS {seq};");

        sb.AppendLine($"CREATE TABLE {target} (");

        var lines = new List<string>();
        foreach (var c in def.Columns)
        {
            var line = new StringBuilder($"  {drv.QuoteIdentifier(c.Name)} {c.DataType}");
            if (!c.Nullable) line.Append(" NOT NULL");
            if (!string.IsNullOrEmpty(c.DefaultValue)) line.Append($" DEFAULT {c.DefaultValue}");
            lines.Add(line.ToString());
        }

        var pk = def.Indexes.FirstOrDefault(i => i.IsPrimary);
        if (pk is not null)
            lines.Add($"  PRIMARY KEY ({string.Join(", ", pk.Columns.Select(drv.QuoteIdentifier))})");

        foreach (var fk in def.ForeignKeys)
            lines.Add($"  CONSTRAINT {drv.QuoteIdentifier(fk.Name)} FOREIGN KEY " +
                      $"({string.Join(", ", fk.Columns.Select(drv.QuoteIdentifier))}) REFERENCES " +
                      $"{drv.QuoteIdentifier(fk.ReferencedTable)} ({string.Join(", ", fk.ReferencedColumns.Select(drv.QuoteIdentifier))})");

        sb.AppendLine(string.Join(",\n", lines));
        sb.AppendLine(");");

        foreach (var ix in def.Indexes.Where(i => !i.IsPrimary))
        {
            var uniq = ix.IsUnique ? "UNIQUE " : "";
            sb.AppendLine($"CREATE {uniq}INDEX {drv.QuoteIdentifier(ix.Name)} ON {target} " +
                          $"({string.Join(", ", ix.Columns.Select(drv.QuoteIdentifier))});");
        }

        if (!string.IsNullOrEmpty(def.Table.Comment))
            sb.AppendLine($"COMMENT ON TABLE {target} IS '{def.Table.Comment.Replace("'", "''")}';");

        foreach (var c in def.Columns.Where(c => !string.IsNullOrEmpty(c.Comment)))
            sb.AppendLine($"COMMENT ON COLUMN {target}.{drv.QuoteIdentifier(c.Name)} IS '{c.Comment!.Replace("'", "''")}';");

        return sb.ToString();
    }

    /// <summary>从 nextval('xxx'::regclass) 形式的默认值里取出序列名（保留原有引号和模式前缀）。</summary>
    public static IEnumerable<string> SequencesOf(TableDefinition def) =>
        def.Columns
            .Select(c => c.DefaultValue is { } d ? System.Text.RegularExpressions.Regex.Match(d, @"nextval\('((?:[^']|'')+)'") : null)
            .Where(m => m is { Success: true })
            .Select(m => m!.Groups[1].Value.Replace("''", "'"))
            .Distinct();
}
