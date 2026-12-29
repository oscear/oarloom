using System.Data;
using System.Data.Common;
using System.Text;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Drivers;

namespace Oarloom.Core.Export;

/// <summary>
/// 导出调度：把一条查询的结果流式写进文件，或把若干张表转储成 SQL 脚本。
/// 全程只持有「当前这一行」，导出千万行的表内存也不涨。
/// </summary>
public static class TableExporter
{
    public static IExportWriter CreateWriter(ExportFormat format, Stream stream, ExportOptions options,
        IDbDriver driver, string? schema, string table) => format switch
    {
        ExportFormat.Csv => new DelimitedWriter(stream, options, string.IsNullOrEmpty(options.Delimiter) ? "," : options.Delimiter),
        ExportFormat.Txt => new DelimitedWriter(stream, options, "\t"),
        ExportFormat.Json => new JsonExportWriter(stream),
        ExportFormat.Excel => new XlsxWriter(stream, options, table),
        _ => new SqlInsertWriter(new StreamWriter(stream, new UTF8Encoding(false), 1 << 16) { NewLine = "\n" },
            ownsWriter: true, options, driver, schema, table)
    };

    /// <summary>执行查询并逐行写出，返回写出的行数。progress 每 1000 行回报一次。</summary>
    public static async Task<long> ExportQueryAsync(DbConnection conn, string sql, IExportWriter writer,
        IProgress<long>? progress = null, CancellationToken ct = default)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;   // 大表导出可能跑很久，不设超时，靠「取消」按钮中止
        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);

        var columns = new ResultColumn[reader.FieldCount];
        for (var i = 0; i < columns.Length; i++)
            columns[i] = new ResultColumn(reader.GetName(i), reader.GetDataTypeName(i), reader.GetFieldType(i), null);

        await writer.BeginAsync(columns);
        long rows = 0;
        var values = new object?[columns.Length];
        while (await reader.ReadAsync(ct))
        {
            for (var i = 0; i < values.Length; i++)
                values[i] = await reader.IsDBNullAsync(i, ct) ? null : reader.GetValue(i);
            await writer.WriteRowAsync(values);
            if (++rows % 1000 == 0) progress?.Report(rows);
        }
        await writer.EndAsync();
        progress?.Report(rows);
        return rows;
    }

    /// <summary>
    /// 转储 SQL 文件：每张表写 DROP + CREATE，可选再写数据。
    /// 建表顺序按外键依赖排好（被引用的表在前），脚本在空库里能直接跑通。
    /// </summary>
    public static async Task DumpSqlAsync(DbConnection conn, IDbDriver driver, string database, string? schema,
        IReadOnlyList<string> tables, bool withData, Stream output, IProgress<string>? log = null, CancellationToken ct = default)
    {
        await using var w = new StreamWriter(output, new UTF8Encoding(false), 1 << 16, leaveOpen: true) { NewLine = "\n" };
        await w.WriteLineAsync("/*");
        await w.WriteLineAsync($" Oarloom 数据转储");
        await w.WriteLineAsync($" 源类型     : {driver.Engine.DisplayName()}");
        await w.WriteLineAsync($" 源数据库   : {database}{(schema is null ? "" : "." + schema)}");
        await w.WriteLineAsync($" 生成时间   : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        await w.WriteLineAsync("*/");
        await w.WriteLineAsync();

        if (driver.Engine == DbEngine.MySql)
        {
            await w.WriteLineAsync("SET NAMES utf8mb4;");
            await w.WriteLineAsync("SET FOREIGN_KEY_CHECKS = 0;");
            await w.WriteLineAsync();
        }

        var (ordered, definitions) = await OrderByDependencyAsync(conn, driver, database, schema, tables, ct);
        var options = new ExportOptions { RowsPerInsert = 100 };

        foreach (var table in ordered)
        {
            ct.ThrowIfCancellationRequested();
            log?.Report($"正在转储表 {table} 的结构");
            var target = driver.QualifiedName(schema, table);
            await w.WriteLineAsync("-- ----------------------------");
            await w.WriteLineAsync($"-- Table structure for {table}");
            await w.WriteLineAsync("-- ----------------------------");
            await w.WriteLineAsync($"DROP TABLE IF EXISTS {target};");
            var ddl = (await driver.GetCreateTableDdlAsync(conn, database, schema, table, ct)).TrimEnd();
            await w.WriteLineAsync(ddl.EndsWith(';') ? ddl : ddl + ";");
            await w.WriteLineAsync();

            if (!withData) continue;
            await w.WriteLineAsync("-- ----------------------------");
            await w.WriteLineAsync($"-- Records of {table}");
            await w.WriteLineAsync("-- ----------------------------");
            await using (var insert = new SqlInsertWriter(w, ownsWriter: false, options, driver, schema, table))
            {
                var rows = await ExportQueryAsync(conn, driver.BuildSelectQuery(schema, table, null, null), insert,
                    new Progress<long>(n => log?.Report($"正在转储表 {table} 的数据：{n:N0} 行")), ct);
                log?.Report($"表 {table}：{rows:N0} 行");
            }

            // PG 系：数据是带着原 id 插进去的，序列要跟上，否则回灌后新增记录会主键冲突
            if (definitions.TryGetValue(table, out var def) && driver.Engine is DbEngine.PostgreSql or DbEngine.Kingbase)
                foreach (var col in def.Columns.Where(c => c.DefaultValue?.Contains("nextval(") == true))
                    foreach (var seq in DdlWriter.SequencesOf(def with { Columns = new[] { col } }))
                        await w.WriteLineAsync($"SELECT setval({driver.QuoteLiteral(seq)}, COALESCE((SELECT MAX({driver.QuoteIdentifier(col.Name)}) FROM {target}), 1));");
            await w.WriteLineAsync();
        }

        if (driver.Engine == DbEngine.MySql)
            await w.WriteLineAsync("SET FOREIGN_KEY_CHECKS = 1;");
        await w.FlushAsync();
    }

    /// <summary>被外键引用的表排在引用它的表前面；有环时保留剩余表的原顺序。</summary>
    private static async Task<(List<string> Ordered, Dictionary<string, TableDefinition> Definitions)> OrderByDependencyAsync(
        DbConnection conn, IDbDriver driver, string database, string? schema, IReadOnlyList<string> tables, CancellationToken ct)
    {
        var set = new HashSet<string>(tables, StringComparer.OrdinalIgnoreCase);
        var deps = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var defs = new Dictionary<string, TableDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tables)
        {
            try
            {
                var def = await driver.DescribeTableAsync(conn, database, schema, t, ct);
                defs[t] = def;
                deps[t] = def.ForeignKeys.Select(f => f.ReferencedTable)
                    .Where(r => set.Contains(r) && !string.Equals(r, t, StringComparison.OrdinalIgnoreCase))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                deps[t] = new HashSet<string>();   // 读不到外键就不参与排序，不影响转储本身
            }
        }

        var result = new List<string>();
        var remaining = tables.ToList();
        while (remaining.Count > 0)
        {
            var ready = remaining.Where(t => deps[t].All(d => result.Contains(d, StringComparer.OrdinalIgnoreCase))).ToList();
            if (ready.Count == 0) { result.AddRange(remaining); break; }
            result.AddRange(ready);
            remaining.RemoveAll(ready.Contains);
        }
        return (result, defs);
    }
}
