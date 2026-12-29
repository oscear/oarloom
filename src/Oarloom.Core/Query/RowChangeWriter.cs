using System.Data.Common;
using System.Globalization;
using System.Text;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Query;

public enum RowChangeKind { Insert, Update, Delete }

/// <summary>
/// 表数据页上的一处待提交修改。
/// Original 是载入时读到的整行原值（插入时为空），NewValues 是按列序号记录的新值：
/// 值为 null 表示设为 NULL，否则是用户输入的文本。
/// </summary>
public sealed record RowChange(RowChangeKind Kind, object?[]? Original, IReadOnlyDictionary<int, string?> NewValues);

public sealed class RowChangeException(string message) : Exception(message);

/// <summary>
/// 把表数据页的修改落库。
///
/// 安全纪律：
///  1. 全部修改放在一个事务里，要么全成功要么全回滚；
///  2. 更新/删除靠「定位列」找回原行：主键 → 非空唯一索引 → 全部可比较的列；
///  3. 每条更新/删除必须恰好影响 1 行，否则整批回滚——宁可报错，不能误改到别的行。
/// </summary>
public static class RowChangeWriter
{
    /// <summary>选出用来定位原行的列（结果集里的列序号），并说明依据。</summary>
    public static (int[] Columns, string Basis) ResolveLocatorColumns(
        IDbDriver driver, IReadOnlyList<ResultColumn> columns, TableDefinition def)
    {
        int IndexOf(string name)
        {
            for (var i = 0; i < columns.Count; i++)
                if (string.Equals(columns[i].Name, name, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        var pk = def.Columns.Where(c => c.IsPrimaryKey).Select(c => IndexOf(c.Name)).ToArray();
        if (pk.Length > 0 && pk.All(i => i >= 0)) return (pk, "主键");

        var notNull = def.Columns.Where(c => !c.Nullable).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var ix in def.Indexes.Where(i => i.IsUnique && i.Columns.All(notNull.Contains)))
        {
            var cols = ix.Columns.Select(IndexOf).ToArray();
            if (cols.All(i => i >= 0)) return (cols, $"唯一索引 {ix.Name}");
        }

        var all = new List<int>();
        for (var i = 0; i < columns.Count; i++)
        {
            var info = def.Columns.FirstOrDefault(c => string.Equals(c.Name, columns[i].Name, StringComparison.OrdinalIgnoreCase));
            if (info is not null && driver.IsComparableType(info.DataType) && columns[i].ClrType != typeof(byte[]))
                all.Add(i);
        }
        return (all.ToArray(), "全部字段（该表没有主键）");
    }

    /// <summary>
    /// 在一个事务里执行全部修改，返回（插入, 更新, 删除）行数。
    /// outer 不为空时（表数据页手动「开始事务」）挂在外层事务上执行、不提交；这一批出错时回滚到批次开始前的保存点，
    /// 不影响事务里之前已应用的修改。log 收到每条执行过的语句（参数已代入成字面量），供历史日志记录。
    /// </summary>
    public static async Task<(int Inserted, int Updated, int Deleted)> ApplyAsync(
        IDbDriver driver, DbConnection conn, string? schema, string table,
        IReadOnlyList<ResultColumn> columns, TableDefinition def,
        IReadOnlyList<RowChange> changes, CancellationToken ct = default,
        DbTransaction? outer = null, Action<string, TimeSpan, string?>? log = null)
    {
        var (locator, _) = ResolveLocatorColumns(driver, columns, def);
        var target = driver.QualifiedName(schema, table);
        string TypeOf(int col) =>
            def.Columns.FirstOrDefault(c => string.Equals(c.Name, columns[col].Name, StringComparison.OrdinalIgnoreCase))?.DataType ?? "";

        // 驱动会给占位符包 CAST 的（PG 系），新值以文本传入由数据库转换；否则在客户端先转类型
        var castInDb = driver.CastParameter("?", "text") != "?";

        if (outer is { SupportsSavepoints: false })
            throw new RowChangeException("当前驱动不支持保存点，无法隔离本次修改。请先结束手动事务。");
        var savepoint = "ol_" + Guid.NewGuid().ToString("N")[..16];
        var tx = outer ?? await conn.BeginTransactionAsync(ct);
        var useSavepoint = outer is not null;
        if (useSavepoint) await outer!.SaveAsync(savepoint, ct);
        int ins = 0, upd = 0, del = 0;
        try
        {
            // 先删再改再插：避免「删掉旧行、插入同主键新行」这类操作因顺序报主键冲突
            foreach (var change in changes.OrderBy(c => c.Kind switch { RowChangeKind.Delete => 0, RowChangeKind.Update => 1, _ => 2 }))
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                var sql = new StringBuilder();
                var n = 0;

                string AddNew(int col, string? text)
                {
                    if (text is null) return "NULL";
                    var p = cmd.CreateParameter();
                    p.ParameterName = driver.ParameterName(n);
                    p.Value = castInDb ? text : ConvertInput(text, columns[col].ClrType);
                    cmd.Parameters.Add(p);
                    return driver.CastParameter(driver.ParameterMarker(n++), TypeOf(col));
                }

                string Where()
                {
                    if (locator.Length == 0)
                        throw new RowChangeException("无法定位记录：该表没有主键，也没有可比较的字段。");
                    var parts = new List<string>();
                    foreach (var col in locator)
                    {
                        var name = driver.QuoteIdentifier(columns[col].Name);
                        var value = change.Original![col];
                        if (value is null) { parts.Add($"{name} IS NULL"); continue; }
                        var p = cmd.CreateParameter();
                        p.ParameterName = driver.ParameterName(n);
                        p.Value = value;
                        cmd.Parameters.Add(p);
                        var marker = driver.ParameterMarker(n++);
                        // 原值为字符串时（枚举、自定义类型在驱动里常读成字符串）同样需要按列类型转换
                        parts.Add($"{name} = {(value is string ? driver.CastParameter(marker, TypeOf(col)) : marker)}");
                    }
                    return string.Join(" AND ", parts);
                }

                switch (change.Kind)
                {
                    case RowChangeKind.Insert:
                    {
                        var cols = change.NewValues.Keys.OrderBy(k => k).ToList();
                        if (cols.Count == 0) continue;
                        var values = cols.Select(c => AddNew(c, change.NewValues[c])).ToList();
                        sql.Append($"INSERT INTO {target} ({string.Join(", ", cols.Select(c => driver.QuoteIdentifier(columns[c].Name)))}) ")
                           .Append($"VALUES ({string.Join(", ", values)})");
                        break;
                    }
                    case RowChangeKind.Update:
                    {
                        if (change.NewValues.Count == 0) continue;
                        var sets = change.NewValues.OrderBy(kv => kv.Key)
                            .Select(kv => $"{driver.QuoteIdentifier(columns[kv.Key].Name)} = {AddNew(kv.Key, kv.Value)}")
                            .ToList();
                        sql.Append($"UPDATE {target} SET {string.Join(", ", sets)} WHERE {Where()}");
                        break;
                    }
                    case RowChangeKind.Delete:
                        sql.Append($"DELETE FROM {target} WHERE {Where()}");
                        break;
                }

                cmd.CommandText = sql.ToString();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                int affected;
                try
                {
                    affected = await cmd.ExecuteNonQueryAsync(ct);
                    log?.Invoke(InlineParameters(driver, cmd), sw.Elapsed, null);
                }
                catch (Exception ex) when (log is not null)
                {
                    log(InlineParameters(driver, cmd), sw.Elapsed, ex.Message);
                    throw;
                }

                if (change.Kind != RowChangeKind.Insert && affected != 1)
                    throw new RowChangeException(affected == 0
                        ? "记录没有找到（可能已被他人修改或删除），全部修改已回滚。"
                        : $"定位条件匹配到 {affected} 行（表中存在完全相同的记录），为避免误改，全部修改已回滚。");

                switch (change.Kind)
                {
                    case RowChangeKind.Insert: ins++; break;
                    case RowChangeKind.Update: upd++; break;
                    default: del++; break;
                }
            }

            if (outer is null) await tx.CommitAsync(ct);
            else if (useSavepoint) await outer.ReleaseAsync(savepoint, ct);
            return (ins, upd, del);
        }
        catch
        {
            try
            {
                if (outer is null) await tx.RollbackAsync(CancellationToken.None);
                else if (useSavepoint) await outer.RollbackAsync(savepoint, CancellationToken.None);
            }
            catch (Exception rollbackError)
            {
                throw new RowChangeException($"回滚未能确认，请检查事务状态，勿直接重试。{rollbackError.Message}");
            }
            throw;
        }
        finally
        {
            if (outer is null) await tx.DisposeAsync();
        }
    }

    /// <summary>把参数值代入成字面量，得到可读、可直接复制执行的语句（只用于显示和日志）。</summary>
    public static string InlineParameters(IDbDriver driver, DbCommand cmd)
    {
        var text = cmd.CommandText;
        // 倒序替换，免得 @p1 先把 @p10 的前缀换掉
        for (var i = cmd.Parameters.Count - 1; i >= 0; i--)
            text = text.Replace(driver.ParameterMarker(i), driver.FormatLiteral(cmd.Parameters[i].Value));
        return text;
    }

    /// <summary>
    /// 把输入文本按列的 .NET 类型转成参数值（PG 系不走这里，在库里 CAST），避免 MySQL 的 bit 列、SQLite 的类型亲和性等把文本存歪。
    /// 转不了就原样传文本，让数据库给出准确的报错。
    /// </summary>
    private static object ConvertInput(string text, Type clrType)
    {
        var inv = CultureInfo.InvariantCulture;
        var t = Nullable.GetUnderlyingType(clrType) ?? clrType;
        try
        {
            if (t == typeof(bool))
                return text.Trim() switch { "1" => true, "0" => false, _ => bool.Parse(text) };
            if (t == typeof(int)) return int.Parse(text, inv);
            if (t == typeof(long)) return long.Parse(text, inv);
            if (t == typeof(short)) return short.Parse(text, inv);
            if (t == typeof(byte)) return byte.Parse(text, inv);
            if (t == typeof(sbyte)) return sbyte.Parse(text, inv);
            if (t == typeof(uint)) return uint.Parse(text, inv);
            if (t == typeof(ulong)) return ulong.Parse(text, inv);
            if (t == typeof(ushort)) return ushort.Parse(text, inv);
            if (t == typeof(decimal)) return decimal.Parse(text, NumberStyles.Number, inv);
            if (t == typeof(double)) return double.Parse(text, NumberStyles.Float, inv);
            if (t == typeof(float)) return float.Parse(text, NumberStyles.Float, inv);
            if (t == typeof(DateTime)) return DateTime.Parse(text, inv);
        }
        catch (FormatException) { }
        catch (OverflowException) { }
        return text;
    }
}
