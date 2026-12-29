using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Drivers;

namespace Oarloom.App.Services;

/// <summary>
/// 补全用的元数据缓存：表名按「库 + 模式」一次取全，字段按表懒加载。
/// 走元数据会话，不占查询页自己的连接（查询页可能正在跑长 SQL）。取失败的结果不缓存，下次再试。
/// </summary>
public sealed class CompletionSource(ConnectionManager connections, ConnectionProfile profile)
{
    private readonly IDbDriver _driver = DriverRegistry.Get(profile.Engine);
    private readonly ConcurrentDictionary<(string?, string?), Task<IReadOnlyList<TableInfo>>> _tables = new();
    private readonly ConcurrentDictionary<(string?, string?, string), Task<IReadOnlyList<ColumnInfo>>> _columns = new();
    private readonly ConcurrentDictionary<string, Task<IReadOnlyList<string>>> _schemas = new();

    public IDbDriver Driver => _driver;

    public Task<IReadOnlyList<TableInfo>> TablesAsync(string? database, string? schema) =>
        Cached(_tables, (database, schema), () => connections.RunAsync(profile, database, c => _driver.ListTablesAsync(c, database ?? "", schema)));

    public Task<IReadOnlyList<ColumnInfo>> ColumnsAsync(string? database, string? schema, string table) =>
        Cached(_columns, (database, schema, table), async () =>
            (IReadOnlyList<ColumnInfo>)(await connections.RunAsync(profile, database, c => _driver.DescribeTableAsync(c, database ?? "", schema, table))).Columns);

    /// <summary>MySQL 返回库名，PG / 达梦返回模式名：「x.」补全时判断 x 是不是库 / 模式。</summary>
    public Task<IReadOnlyList<string>> ContainersAsync(string? database) =>
        Cached(_schemas, database ?? "", async () => profile.Engine switch
        {
            DbEngine.MySql => (IReadOnlyList<string>)(await connections.RunAsync(profile, database, c => _driver.ListDatabasesAsync(c))).Select(d => d.Name).ToList(),
            DbEngine.Sqlite => new List<string> { "main" },
            _ => (await connections.RunAsync(profile, database, c => _driver.ListSchemasAsync(c, database ?? ""))).Select(s => s.Name).ToList()
        });

    /// <summary>执行了 DDL 之后调用，下次补全重新取。</summary>
    public void Invalidate()
    {
        _tables.Clear();
        _columns.Clear();
        _schemas.Clear();
    }

    private static Task<TValue> Cached<TKey, TValue>(ConcurrentDictionary<TKey, Task<TValue>> cache, TKey key, Func<Task<TValue>> load) where TKey : notnull
    {
        var task = cache.GetOrAdd(key, _ => load());
        if (task.IsFaulted || task.IsCanceled)
        {
            cache.TryRemove(key, out _);
            task = cache.GetOrAdd(key, _ => load());
        }
        return task;
    }
}
