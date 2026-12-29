using System.Data.Common;
using System.Text.RegularExpressions;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Design;

/// <summary>
/// 复制表（右键「复制表 → 结构和数据 / 仅结构」）。新表带上字段、默认值、主键、索引；外键不复制。
///  - MySQL：CREATE TABLE … LIKE，再 INSERT … SELECT；
///  - PG / 金仓：CREATE TABLE (LIKE … INCLUDING ALL)，serial 字段另建自己的序列，免得和原表共用一个序列；
///  - SQLite：取 sqlite_master 里的原始建表语句改名，索引一并复制；
///  - 达梦：CREATE TABLE … LIKE，自增列插入时打开 IDENTITY_INSERT。
/// 全部语句返回给调用方记历史日志。
/// </summary>
public static class TableCopier
{
    public static async Task<IReadOnlyList<string>> CopyAsync(IDbDriver driver, DbConnection conn, string database, string? schema,
        string source, string target, bool withData, CancellationToken ct = default)
    {
        var executed = new List<string>();
        var src = driver.QualifiedName(schema, source);
        var dst = driver.QualifiedName(schema, target);

        async Task Exec(string sql)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(ct);
            executed.Add(sql);
        }

        async Task<List<string>> Strings(string sql)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            var list = new List<string>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) if (!r.IsDBNull(0)) list.Add(r.GetString(0));
            return list;
        }

        switch (driver.Engine)
        {
            case DbEngine.MySql:
                await Exec($"CREATE TABLE {dst} LIKE {src}");
                if (withData) await Exec($"INSERT INTO {dst} SELECT * FROM {src}");
                break;

            case DbEngine.PostgreSql or DbEngine.Kingbase:
            {
                var def = await driver.DescribeTableAsync(conn, database, schema, source, ct);
                await using (var tx = await conn.BeginTransactionAsync(ct))
                {
                    async Task TxExec(string sql)
                    {
                        await using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = sql;
                        await cmd.ExecuteNonQueryAsync(ct);
                        executed.Add(sql);
                    }

                    await TxExec($"CREATE TABLE {dst} (LIKE {src} INCLUDING ALL)");
                    // serial 字段：默认值 nextval('原表序列')，给新表建独立序列
                    var serials = def.Columns.Where(c => c.DefaultValue?.StartsWith("nextval(", StringComparison.OrdinalIgnoreCase) == true).ToList();
                    foreach (var c in serials)
                    {
                        var seqName = $"{target}_{c.Name}_seq";
                        var seq = driver.QualifiedName(schema, seqName);
                        await TxExec($"CREATE SEQUENCE {seq} OWNED BY {dst}.{driver.QuoteIdentifier(c.Name)}");
                        await TxExec($"ALTER TABLE {dst} ALTER COLUMN {driver.QuoteIdentifier(c.Name)} SET DEFAULT nextval({driver.QuoteLiteral(seq)}::regclass)");
                    }
                    if (withData)
                    {
                        await TxExec($"INSERT INTO {dst} OVERRIDING SYSTEM VALUE SELECT * FROM {src}");
                        foreach (var c in serials)
                        {
                            var seq = driver.QualifiedName(schema, $"{target}_{c.Name}_seq");
                            var col = driver.QuoteIdentifier(c.Name);
                            await TxExec($"SELECT setval({driver.QuoteLiteral(seq)}::regclass, COALESCE((SELECT MAX({col}) FROM {dst}), 0) + 1, false)");
                        }
                        // identity 字段的序列也要跟上已有的最大值
                        foreach (var c in def.Columns.Where(c => c.IsAutoIncrement && !serials.Contains(c)))
                        {
                            var col = driver.QuoteIdentifier(c.Name);
                            await TxExec($"SELECT setval(pg_get_serial_sequence({driver.QuoteLiteral(dst)}, {driver.QuoteLiteral(c.Name)}), COALESCE((SELECT MAX({col}) FROM {dst}), 0) + 1, false)");
                        }
                    }
                    await tx.CommitAsync(ct);
                }
                break;
            }

            case DbEngine.Sqlite:
            {
                var create = (await Strings($"SELECT sql FROM sqlite_master WHERE type = 'table' AND name = {driver.QuoteLiteral(source)}")).FirstOrDefault()
                             ?? throw new InvalidOperationException($"找不到表「{source}」的建表语句");
                var indexes = await Strings($"SELECT sql FROM sqlite_master WHERE type = 'index' AND tbl_name = {driver.QuoteLiteral(source)} AND sql IS NOT NULL");
                await using var tx = await conn.BeginTransactionAsync(ct);
                async Task TxExec(string sql)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = sql;
                    await cmd.ExecuteNonQueryAsync(ct);
                    executed.Add(sql);
                }
                await TxExec(RenameCreateTable(create, driver.QuoteIdentifier(target)));
                foreach (var ix in indexes)
                    await TxExec(RenameCreateIndex(ix, target, driver.QuoteIdentifier(target), driver));
                if (withData) await TxExec($"INSERT INTO {dst} SELECT * FROM {src}");
                await tx.CommitAsync(ct);
                break;
            }

            default:
            {
                await Exec($"CREATE TABLE {dst} LIKE {src}");
                if (withData)
                {
                    var def = await driver.DescribeTableAsync(conn, database, schema, target, ct);
                    var identity = def.Columns.Any(c => c.IsAutoIncrement);
                    if (identity) await Exec($"SET IDENTITY_INSERT {dst} ON");
                    var cols = string.Join(", ", def.Columns.Select(c => driver.QuoteIdentifier(c.Name)));
                    await Exec($"INSERT INTO {dst} ({cols}) SELECT {cols} FROM {src}");
                    if (identity) await Exec($"SET IDENTITY_INSERT {dst} OFF");
                    await Exec("COMMIT");
                }
                break;
            }
        }
        return executed;
    }

    /// <summary>把 CREATE TABLE [IF NOT EXISTS] 旧名 换成新名，保留原语句其余部分。</summary>
    public static string RenameCreateTable(string createSql, string quotedNewName)
    {
        var m = Regex.Match(createSql, @"^\s*CREATE\s+(TEMP\s+|TEMPORARY\s+)?TABLE\s+(IF\s+NOT\s+EXISTS\s+)?(""[^""]+""|`[^`]+`|\[[^\]]+\]|[^\s(]+)", RegexOptions.IgnoreCase);
        if (!m.Success) throw new InvalidOperationException("无法识别建表语句");
        var name = m.Groups[3];
        return createSql[..name.Index] + quotedNewName + createSql[(name.Index + name.Length)..];
    }

    /// <summary>CREATE [UNIQUE] INDEX 名 ON 旧表 → 名改为 新表_原名，表改为新表。</summary>
    public static string RenameCreateIndex(string indexSql, string newTable, string quotedNewTable, IDbDriver driver)
    {
        var m = Regex.Match(indexSql, @"^\s*CREATE\s+(UNIQUE\s+)?INDEX\s+(IF\s+NOT\s+EXISTS\s+)?(""[^""]+""|`[^`]+`|\[[^\]]+\]|[^\s(]+)\s+ON\s+(""[^""]+""|`[^`]+`|\[[^\]]+\]|[^\s(]+)", RegexOptions.IgnoreCase);
        if (!m.Success) throw new InvalidOperationException("无法识别索引语句");
        var indexName = m.Groups[3].Value.Trim('"', '`', '[', ']');
        var sql = indexSql[..m.Groups[4].Index] + quotedNewTable + indexSql[(m.Groups[4].Index + m.Groups[4].Length)..];
        return sql[..m.Groups[3].Index] + driver.QuoteIdentifier($"{newTable}_{indexName}") + sql[(m.Groups[3].Index + m.Groups[3].Length)..];
    }
}
