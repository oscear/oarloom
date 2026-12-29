using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Import;

/// <summary>导入模式。除「追加」「复制」外都需要主键（或用户勾选的键字段）来匹配已有记录。</summary>
public enum ImportMode
{
    /// <summary>追加：全部插入。</summary>
    Append,
    /// <summary>更新：按键匹配到的记录更新，匹配不到的跳过。</summary>
    Update,
    /// <summary>追加 / 更新：匹配到就更新，匹配不到就插入。</summary>
    AppendUpdate,
    /// <summary>追加不更新：匹配到就跳过，匹配不到就插入。</summary>
    AppendSkip,
    /// <summary>删除：删掉按键匹配到的记录。</summary>
    Delete,
    /// <summary>复制：先清空目标表再全部插入。</summary>
    Copy
}

public static class ImportModes
{
    public static string DisplayName(this ImportMode m) => m switch
    {
        ImportMode.Append => "追加：添加记录到目标表",
        ImportMode.Update => "更新：用源记录更新目标表中匹配的记录",
        ImportMode.AppendUpdate => "追加或更新：匹配的记录更新，不匹配的添加",
        ImportMode.AppendSkip => "追加不更新：只添加目标表中不存在的记录",
        ImportMode.Delete => "删除：删除目标表中与源记录匹配的记录",
        ImportMode.Copy => "复制：清空目标表后添加全部记录",
        _ => m.ToString()
    };

    public static bool NeedsKey(this ImportMode m) => m is ImportMode.Update or ImportMode.AppendUpdate or ImportMode.AppendSkip or ImportMode.Delete;
}

/// <summary>一个源字段对应的目标字段。没映射（忽略）的源字段不出现在列表里。</summary>
public sealed record ImportColumnMap(int SourceIndex, string Target);

public sealed class ImportOptions
{
    public ImportMode Mode { get; set; } = ImportMode.Append;
    /// <summary>匹配记录用的目标字段（通常是主键）。</summary>
    public IReadOnlyList<string> KeyColumns { get; set; } = Array.Empty<string>();
    public bool ContinueOnError { get; set; }
    /// <summary>每多少行提交一次事务。</summary>
    public int CommitEvery { get; set; } = 1000;
    /// <summary>非文本字段的空字符串写成 NULL（文本字段保留空串）。</summary>
    public bool EmptyAsNull { get; set; } = true;
}

public sealed class ImportStats
{
    public long Processed, Inserted, Updated, Deleted, Skipped, Errors;
    public TimeSpan Elapsed;

    public override string ToString() =>
        $"已处理 {Processed:N0} 行：添加 {Inserted:N0}，更新 {Updated:N0}，删除 {Deleted:N0}，跳过 {Skipped:N0}，错误 {Errors:N0}";
}

/// <summary>
/// 把行数据写进目标表。所有值都以文本参数传入，由数据库按列类型转换（PG 系显式 CAST）；
/// 每种模式预先准备好语句，逐行只换参数值。按 CommitEvery 分批提交；
/// 出错时：不继续则回滚当前批次并停止（之前提交的批次保留），继续则记下错误跳过这一行（PG 用保存点保证事务不被中止）。
/// </summary>
public static class DataImporter
{
    private sealed class Stmt(DbCommand cmd, int[] valueColumns)
    {
        public DbCommand Command { get; } = cmd;
        /// <summary>每个参数取映射里第几个字段的值。</summary>
        public int[] ValueColumns { get; } = valueColumns;
    }

    public static async Task<ImportStats> ImportAsync(
        IDbDriver driver, DbConnection conn, string? schema, string table, TableDefinition definition,
        IEnumerable<(long Row, string?[] Values)> rows, IReadOnlyList<ImportColumnMap> map, ImportOptions options,
        Action<ImportStats, string?>? progress = null, CancellationToken ct = default)
    {
        var stats = new ImportStats();
        var sw = Stopwatch.StartNew();
        if (map.Count == 0) throw new InvalidOperationException("没有映射任何字段。");
        if (options.Mode.NeedsKey() && options.KeyColumns.Count == 0)
            throw new InvalidOperationException("该导入模式需要至少一个主键字段来匹配记录。");

        var target = driver.QualifiedName(schema, table);
        var mapped = map.Select(m => m.Target).ToList();
        var keyIdx = options.KeyColumns.Select(k => mapped.FindIndex(t => string.Equals(t, k, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (keyIdx.Any(i => i < 0)) throw new InvalidOperationException("主键字段必须是已映射的字段。");
        var setIdx = Enumerable.Range(0, mapped.Count).Where(i => !keyIdx.Contains(i)).ToArray();
        if (setIdx.Length == 0) setIdx = keyIdx;

        string TypeOf(string column) =>
            definition.Columns.FirstOrDefault(c => string.Equals(c.Name, column, StringComparison.OrdinalIgnoreCase))?.DataType ?? "";
        var types = mapped.Select(TypeOf).ToArray();
        var textual = types.Select(IsTextType).ToArray();
        var usePg = driver.CastParameter("?", "text") != "?";
        var savepoints = usePg && options.ContinueOnError;

        DbTransaction? tx = null;
        var batch = 0;
        var commandList = new List<DbCommand>();

        Stmt Build(string sql, int[] valueColumns)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            for (var i = 0; i < valueColumns.Length; i++)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = driver.ParameterName(i);
                cmd.Parameters.Add(p);
            }
            commandList.Add(cmd);
            return new Stmt(cmd, valueColumns);
        }

        var n = 0;
        string Param(int column) => driver.CastParameter(driver.ParameterMarker(n++), types[column]);
        string Name(int column) => driver.QuoteIdentifier(mapped[column]);
        string KeyWhere()
        {
            return string.Join(" AND ", keyIdx.Select(k => $"{Name(k)} = {Param(k)}"));
        }

        n = 0;
        var all = Enumerable.Range(0, mapped.Count).ToArray();
        var insert = Build($"INSERT INTO {target} ({string.Join(", ", all.Select(Name))}) VALUES ({string.Join(", ", all.Select(Param))})", all);
        Stmt? update = null, exists = null, delete = null;
        if (options.Mode is ImportMode.Update or ImportMode.AppendUpdate)
        {
            n = 0;
            var sets = string.Join(", ", setIdx.Select(i => $"{Name(i)} = {Param(i)}"));
            update = Build($"UPDATE {target} SET {sets} WHERE {KeyWhere()}", setIdx.Concat(keyIdx).ToArray());
        }
        if (options.Mode == ImportMode.AppendSkip)
        {
            n = 0;
            exists = Build($"SELECT COUNT(*) FROM {target} WHERE {KeyWhere()}", keyIdx);
        }
        if (options.Mode == ImportMode.Delete)
        {
            n = 0;
            delete = Build($"DELETE FROM {target} WHERE {KeyWhere()}", keyIdx);
        }

        async Task BeginAsync()
        {
            tx = await conn.BeginTransactionAsync(ct);
            foreach (var c in commandList) c.Transaction = tx;
        }

        async Task CommitAsync()
        {
            if (tx is null) return;
            await tx.CommitAsync(ct);
            await tx.DisposeAsync();
            tx = null;
            batch = 0;
        }

        object Value(string? text, int column)
        {
            if (text is null) return DBNull.Value;
            if (text.Length == 0 && options.EmptyAsNull && !textual[column]) return DBNull.Value;
            if (!usePg && IsBitType(types[column]))
                return text.Trim().ToLowerInvariant() switch { "1" or "true" or "是" or "y" => 1UL, "0" or "false" or "否" or "n" => 0UL, _ => text };
            return text;
        }

        async Task<int> RunAsync(Stmt stmt, string?[] values, bool scalar = false)
        {
            for (var i = 0; i < stmt.ValueColumns.Length; i++)
                stmt.Command.Parameters[i].Value = Value(values[stmt.ValueColumns[i]], stmt.ValueColumns[i]);
            if (scalar) return Convert.ToInt32(await stmt.Command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            return await stmt.Command.ExecuteNonQueryAsync(ct);
        }

        var lastReport = Stopwatch.StartNew();
        try
        {
            await BeginAsync();
            if (options.Mode == ImportMode.Copy)
            {
                await using var clear = conn.CreateCommand();
                clear.Transaction = tx;
                clear.CommandText = $"DELETE FROM {target}";
                var removed = await clear.ExecuteNonQueryAsync(ct);
                progress?.Invoke(stats, $"已清空目标表（删除 {removed:N0} 行）");
            }

            foreach (var (rowNumber, source) in rows)
            {
                ct.ThrowIfCancellationRequested();
                var values = map.Select(m => m.SourceIndex < source.Length ? source[m.SourceIndex] : null).ToArray();
                stats.Processed++;

                if (options.Mode.NeedsKey() && keyIdx.Any(k => string.IsNullOrEmpty(values[k])))
                {
                    stats.Errors++;
                    progress?.Invoke(stats, $"第 {rowNumber} 行：主键字段为空，跳过");
                    if (!options.ContinueOnError) throw new ImportStoppedException($"第 {rowNumber} 行：主键字段为空");
                    continue;
                }

                if (savepoints) await tx!.SaveAsync("oarloom_row", ct);
                try
                {
                    switch (options.Mode)
                    {
                        case ImportMode.Append or ImportMode.Copy:
                            await RunAsync(insert, values);
                            stats.Inserted++;
                            break;
                        case ImportMode.Update:
                            if (await RunAsync(update!, values) > 0) stats.Updated++; else stats.Skipped++;
                            break;
                        case ImportMode.AppendUpdate:
                            if (await RunAsync(update!, values) > 0) stats.Updated++;
                            else { await RunAsync(insert, values); stats.Inserted++; }
                            break;
                        case ImportMode.AppendSkip:
                            if (await RunAsync(exists!, values, scalar: true) > 0) stats.Skipped++;
                            else { await RunAsync(insert, values); stats.Inserted++; }
                            break;
                        case ImportMode.Delete:
                            if (await RunAsync(delete!, values) > 0) stats.Deleted++; else stats.Skipped++;
                            break;
                    }
                    if (savepoints) await tx!.ReleaseAsync("oarloom_row", ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    stats.Errors++;
                    progress?.Invoke(stats, $"第 {rowNumber} 行：{ex.Message}");
                    if (!options.ContinueOnError) throw new ImportStoppedException($"第 {rowNumber} 行：{ex.Message}", ex);
                    if (savepoints) await tx!.RollbackAsync("oarloom_row", ct);
                }

                if (++batch >= Math.Max(1, options.CommitEvery))
                {
                    await CommitAsync();
                    await BeginAsync();
                }
                if (lastReport.ElapsedMilliseconds >= 250)
                {
                    stats.Elapsed = sw.Elapsed;
                    progress?.Invoke(stats, null);
                    lastReport.Restart();
                }
            }
            await CommitAsync();
        }
        catch
        {
            if (tx is not null)
            {
                try { await tx.RollbackAsync(CancellationToken.None); } catch { /* 连接已断 */ }
                await tx.DisposeAsync();
            }
            throw;
        }
        finally
        {
            foreach (var c in commandList) await c.DisposeAsync();
            stats.Elapsed = sw.Elapsed;
        }
        progress?.Invoke(stats, null);
        return stats;
    }

    private static bool IsTextType(string type)
    {
        var t = type.ToLowerInvariant();
        return t.Length == 0 || t.Contains("char") || t.Contains("text") || t.Contains("clob") || t.Contains("json") || t.Contains("enum")
               || t.StartsWith("set") || t.Contains("string") || t == "name" || t.Contains("xml");
    }

    private static bool IsBitType(string type)
    {
        var t = type.ToLowerInvariant();
        return t.StartsWith("bit") || t is "tinyint(1)" or "boolean" or "bool";
    }

    // ================= 新建目标表 =================

    /// <summary>
    /// 按样本值推断字段类型：全是整数 → int / bigint；带小数 → decimal(p,s)；日期 / 日期时间；其余按最大长度给 varchar，太长给文本类型。
    /// 以 0 开头的数字串（编号、邮编）和超过 18 位的数字串（身份证号、订单号）按字符串处理。
    /// </summary>
    public static string InferType(DbEngine engine, IEnumerable<string?> samples)
    {
        bool anyValue = false, allInt = true, allDecimal = true, allDate = true, allDateTime = true;
        int maxLength = 0, maxIntDigits = 1, maxScale = 0;
        long maxAbs = 0;
        foreach (var raw in samples)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            anyValue = true;
            var v = raw.Trim();
            maxLength = Math.Max(maxLength, raw.Length);
            var intLike = IntPattern.IsMatch(v) && !(v.TrimStart('-').Length > 1 && v.TrimStart('-')[0] == '0') && v.TrimStart('-').Length <= 18;
            var decLike = DecimalPattern.IsMatch(v) && !(v.TrimStart('-').Length > 1 && v.TrimStart('-')[0] == '0' && v.TrimStart('-')[1] != '.');
            if (!intLike) allInt = false;
            if (!intLike && !decLike) allDecimal = false;
            if (intLike && long.TryParse(v, out var l)) maxAbs = Math.Max(maxAbs, Math.Abs(l));
            if (decLike || intLike)
            {
                var digits = v.TrimStart('-');
                var dot = digits.IndexOf('.');
                maxIntDigits = Math.Max(maxIntDigits, dot < 0 ? digits.Length : dot);
                if (dot >= 0) maxScale = Math.Max(maxScale, digits.Length - dot - 1);
            }
            var isDate = DatePattern.IsMatch(v);
            var isDateTime = DateTimePattern.IsMatch(v);
            if (!isDate) allDate = false;
            if (!isDate && !isDateTime) allDateTime = false;
        }

        var pg = engine is DbEngine.PostgreSql or DbEngine.Kingbase;
        if (!anyValue) return engine == DbEngine.Sqlite ? "TEXT" : pg ? "varchar(255)" : engine == DbEngine.Dameng ? "VARCHAR(255)" : "varchar(255)";
        if (allInt)
        {
            var big = maxAbs > int.MaxValue;
            return engine switch
            {
                DbEngine.Sqlite => "INTEGER",
                DbEngine.Dameng => big ? "BIGINT" : "INT",
                _ when pg => big ? "bigint" : "integer",
                _ => big ? "bigint" : "int"
            };
        }
        if (allDecimal)
        {
            var scale = Math.Min(maxScale, 10);
            var precision = Math.Min(38, maxIntDigits + scale + 2);
            return engine switch
            {
                DbEngine.Sqlite => "NUMERIC",
                DbEngine.Dameng => $"DECIMAL({precision},{scale})",
                _ when pg => $"numeric({precision},{scale})",
                _ => $"decimal({precision},{scale})"
            };
        }
        if (allDate) return engine == DbEngine.Sqlite ? "TEXT" : engine == DbEngine.Dameng ? "DATE" : "date";
        if (allDateTime) return engine switch
        {
            DbEngine.Sqlite => "TEXT",
            DbEngine.Dameng => "TIMESTAMP",
            _ when pg => "timestamp",
            _ => "datetime"
        };

        var length = RoundLength(maxLength);
        return engine switch
        {
            DbEngine.Sqlite => "TEXT",
            DbEngine.Dameng => length > 4000 ? "CLOB" : $"VARCHAR({Math.Min(length * 3, 8188)})",   // 达梦默认按字节计长，中文放大
            _ when pg => length > 4000 ? "text" : $"varchar({length})",
            _ => length > 4000 ? "longtext" : $"varchar({length})"
        };
    }

    private static int RoundLength(int n) => n switch
    {
        <= 50 => 50,
        <= 100 => 100,
        <= 255 => 255,
        <= 500 => 500,
        <= 1000 => 1000,
        <= 2000 => 2000,
        <= 4000 => 4000,
        _ => n
    };

    private static readonly Regex IntPattern = new(@"^-?\d+$", RegexOptions.Compiled);
    private static readonly Regex DecimalPattern = new(@"^-?\d+\.\d+$", RegexOptions.Compiled);
    private static readonly Regex DatePattern = new(@"^\d{4}[-/]\d{1,2}[-/]\d{1,2}$", RegexOptions.Compiled);
    private static readonly Regex DateTimePattern = new(@"^\d{4}[-/]\d{1,2}[-/]\d{1,2}[ T]\d{1,2}:\d{2}(:\d{2}(\.\d+)?)?$", RegexOptions.Compiled);

    public static string BuildCreateTable(IDbDriver driver, string? schema, string table,
        IReadOnlyList<(string Name, string Type)> columns, IReadOnlyList<string> keys)
    {
        var sb = new StringBuilder();
        sb.Append("CREATE TABLE ").Append(driver.QualifiedName(schema, table)).Append(" (\n");
        var lines = columns.Select(c => $"  {driver.QuoteIdentifier(c.Name)} {c.Type}{(keys.Contains(c.Name, StringComparer.OrdinalIgnoreCase) ? " NOT NULL" : "")}").ToList();
        if (keys.Count > 0) lines.Add($"  PRIMARY KEY ({string.Join(", ", keys.Select(driver.QuoteIdentifier))})");
        sb.Append(string.Join(",\n", lines)).Append("\n)");
        return sb.ToString();
    }
}

public sealed class ImportStoppedException(string message, Exception? inner = null) : Exception(message, inner);
