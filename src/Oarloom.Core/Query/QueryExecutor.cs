using System.Data.Common;
using System.Diagnostics;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Query;

/// <summary>
/// 脚本执行器。
///
/// 内存纪律（本项目相对传统客户端的核心差异）：
///  1. 每个结果集一次最多物化 FetchSize 行，不管服务端返回多少；
///  2. 行用 object?[] 存，不经过 DataTable；
///  3. 多读一次用于设置 HasMore，不保存该行。
/// 上限作用于每个结果集的行数，不限制单个字段大小，也不限制驱动或服务端的内存使用。
/// </summary>
public sealed class QueryExecutor
{
    /// <summary>每个结果集保留的最大行数。</summary>
    public int FetchSize { get; set; } = 1000;

    /// <summary>拆分脚本用的方言（DELIMITER、$$ 等）。</summary>
    public SqlDialect Dialect { get; set; } = SqlDialect.Generic;

    /// <summary>手动事务模式下，语句要挂在这个事务上执行（MySqlConnector / SQLite 要求显式指定）。</summary>
    public DbTransaction? Transaction { get; set; }

    /// <summary>每执行完一条语句回调一次：语句、耗时、错误（成功为 null），供历史日志记录。</summary>
    public Action<string, TimeSpan, string?>? StatementExecuted { get; set; }

    public async Task<ExecutionOutcome> ExecuteScriptAsync(
        DbConnection conn, string script, CancellationToken ct = default)
    {
        var outcome = new ExecutionOutcome();
        var total = Stopwatch.StartNew();

        foreach (var stmt in SqlSplitter.Split(script, Dialect))
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = stmt;
                cmd.Transaction = Transaction;

                if (SqlSplitter.ReturnsRows(stmt))
                {
                    // SequentialAccess 让驱动不必缓存整行，配合按需读进一步压低峰值内存
                    await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.Default, ct);
                    do
                    {
                        if (reader.FieldCount == 0) continue;
                        var rs = await ReadBatchAsync(reader, stmt, ct);
                        rs.Elapsed = sw.Elapsed;
                        outcome.ResultSets.Add(rs);
                    } while (await reader.NextResultAsync(ct));
                }
                else
                {
                    var affected = await cmd.ExecuteNonQueryAsync(ct);
                    outcome.ResultSets.Add(new ResultSet
                    {
                        Columns = Array.Empty<ResultColumn>(),
                        Rows = new List<object?[]>(),
                        AffectedRows = affected,
                        Sql = stmt,
                        Elapsed = sw.Elapsed
                    });
                    outcome.Messages.Add($"受影响的行: {affected}   耗时: {sw.ElapsedMilliseconds} ms");
                }
                StatementExecuted?.Invoke(stmt, sw.Elapsed, null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                StatementExecuted?.Invoke(stmt, sw.Elapsed, ex.Message);
                outcome.Error = ex.Message;
                outcome.Messages.Add($"错误: {ex.Message}");
                break;   // 脚本出错即中止后续语句
            }
        }

        outcome.TotalElapsed = total.Elapsed;
        return outcome;
    }

    /// <summary>从已打开的 reader 上再取一批，供网格「加载更多」调用。</summary>
    public async Task<ResultSet> ReadBatchAsync(DbDataReader reader, string sql, CancellationToken ct = default)
    {
        var cols = new ResultColumn[reader.FieldCount];
        for (var i = 0; i < reader.FieldCount; i++)
            cols[i] = new ResultColumn(
                reader.GetName(i),
                SafeTypeName(reader, i),
                reader.GetFieldType(i) ?? typeof(object),
                null);

        var rows = new List<object?[]>(Math.Min(FetchSize, 256));
        var hasMore = false;

        while (await reader.ReadAsync(ct))
        {
            if (rows.Count >= FetchSize) { hasMore = true; break; }

            var row = new object?[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }

        return new ResultSet { Columns = cols, Rows = rows, HasMore = hasMore, Sql = sql };
    }

    /// <summary>个别驱动在某些类型上会对 GetDataTypeName 抛异常，兜一下避免整次查询失败。</summary>
    private static string SafeTypeName(DbDataReader reader, int i)
    {
        try { return reader.GetDataTypeName(i); }
        catch { return reader.GetFieldType(i)?.Name ?? "unknown"; }
    }
}
