using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Drivers;

namespace Oarloom.App.Services;

/// <summary>
/// 连接管理。两类连接：
///
///  1. 元数据会话：对象树、对象列表、信息窗格共用。按「连接」开一条，
///     对 MySQL/PG/金仓 这种连接绑定在库上的引擎，按「连接 + 库」各开一条。
///     每条会话带一把锁，树和对象页同时查元数据时排队，不会抢同一条连接报错。
///
///  2. 独占连接：每个表数据页、查询页自己开一条，关页签即释放。
///     一个查询窗口跑长 SQL 不会卡住树和别的窗口。
/// </summary>
public sealed class ConnectionManager : IAsyncDisposable
{
    private sealed class Session
    {
        public required ConnectionProfile Profile { get; init; }
        public DbConnection? Conn { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    private readonly Dictionary<(Guid Id, string Db), Session> _sessions = new();
    private readonly object _sync = new();

    /// <summary>把连接配置改写成指向某个库。只有连接绑定库的引擎才改。</summary>
    public static ConnectionProfile ForDatabase(ConnectionProfile profile, string? database)
    {
        var drv = DriverRegistry.Get(profile.Engine);
        if (!drv.SessionPerDatabase || string.IsNullOrEmpty(database)) return profile;
        var p = profile.Clone();
        p.Database = database;
        return p;
    }

    private static string KeyDb(ConnectionProfile profile, string? database) =>
        DriverRegistry.Get(profile.Engine).SessionPerDatabase ? database ?? "" : "";

    public bool IsOpen(Guid profileId)
    {
        lock (_sync) return _sessions.Keys.Any(k => k.Id == profileId);
    }

    public bool IsDatabaseOpen(ConnectionProfile profile, string database)
    {
        lock (_sync) return _sessions.ContainsKey((profile.Id, KeyDb(profile, database)));
    }

    /// <summary>在元数据会话上执行一段工作；会话不存在或已断开时自动（重新）连接。</summary>
    public async Task<T> RunAsync<T>(ConnectionProfile profile, string? database,
        Func<DbConnection, Task<T>> work, CancellationToken ct = default)
    {
        Session s;
        lock (_sync)
        {
            var key = (profile.Id, KeyDb(profile, database));
            if (!_sessions.TryGetValue(key, out s!))
                _sessions[key] = s = new Session { Profile = ForDatabase(profile, database) };
        }

        await s.Gate.WaitAsync(ct);
        try
        {
            if (s.Conn is null || s.Conn.State != System.Data.ConnectionState.Open)
            {
                if (s.Conn is not null) await s.Conn.DisposeAsync();
                s.Conn = null;
                var conn = DriverRegistry.Get(profile.Engine).CreateConnection(s.Profile);
                await conn.OpenAsync(ct);
                s.Conn = conn;
            }
            return await work(s.Conn);
        }
        catch
        {
            // 连不上时别把空会话留在表里，否则「已连接」状态会误判
            if (s.Conn is null)
                lock (_sync) _sessions.Remove((profile.Id, KeyDb(profile, database)));
            throw;
        }
        finally { s.Gate.Release(); }
    }

    public Task RunAsync(ConnectionProfile profile, string? database,
        Func<DbConnection, Task> work, CancellationToken ct = default) =>
        RunAsync<bool>(profile, database, async c => { await work(c); return true; }, ct);

    /// <summary>给数据页/查询页开一条独占连接，调用方负责释放。</summary>
    public static async Task<DbConnection> OpenDedicatedAsync(ConnectionProfile profile, string? database, CancellationToken ct = default)
    {
        var conn = DriverRegistry.Get(profile.Engine).CreateConnection(ForDatabase(profile, database));
        try
        {
            await conn.OpenAsync(ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    /// <summary>关闭一个连接下的全部元数据会话（右键「关闭连接」）。</summary>
    public Task CloseAsync(Guid profileId) => CloseWhereAsync(k => k.Id == profileId);

    /// <summary>关闭单个库的会话（右键「关闭数据库」）。</summary>
    public Task CloseDatabaseAsync(ConnectionProfile profile, string database)
    {
        var db = KeyDb(profile, database);
        return CloseWhereAsync(k => k.Id == profile.Id && k.Db == db && db != "");
    }

    private async Task CloseWhereAsync(Func<(Guid Id, string Db), bool> match)
    {
        List<Session> victims;
        lock (_sync)
        {
            var keys = _sessions.Keys.Where(match).ToList();
            victims = keys.Select(k => _sessions[k]).ToList();
            foreach (var k in keys) _sessions.Remove(k);
        }
        foreach (var s in victims)
        {
            await s.Gate.WaitAsync();
            try { if (s.Conn is not null) await s.Conn.DisposeAsync(); }
            finally { s.Gate.Release(); }
        }
    }

    /// <summary>取服务器版本，信息窗格用；未连接返回 null，不为了看版本去主动建连。</summary>
    public string? ServerVersion(Guid profileId)
    {
        lock (_sync)
            return _sessions.Where(kv => kv.Key.Id == profileId)
                .Select(kv => kv.Value.Conn?.State == System.Data.ConnectionState.Open ? kv.Value.Conn.ServerVersion : null)
                .FirstOrDefault(v => !string.IsNullOrEmpty(v));
    }

    /// <summary>
    /// 测试连接：只开一次就关，用于新建连接对话框的「测试连接」按钮。
    /// 不进池，避免把一个配错的连接留在池里。
    /// </summary>
    public static async Task<(bool ok, string message)> TestAsync(ConnectionProfile profile, CancellationToken ct = default)
    {
        try
        {
            if (profile.Engine.IsKeyValue())
            {
                await using var redis = await Oarloom.Core.Redis.RedisDataSource.ConnectAsync(profile, ct);
                var dbs = await redis.ListDatabasesAsync(ct);
                return (true, $"连接成功。\n共 {dbs.Count} 个数据库。");
            }
            var drv = DriverRegistry.Get(profile.Engine);
            await using var conn = drv.CreateConnection(profile);
            await conn.OpenAsync(ct);
            if (profile.Engine.IsFileBased())
            {
                // 文件库「连上」不说明什么，把文件大小和表数一起报出来，连错文件一眼就能看出来
                var f = await Oarloom.Core.Drivers.SqliteDriver.DescribeFileAsync(conn, profile.Database, ct);
                return (true, $"连接成功。{Oarloom.Core.Drivers.SqliteDriver.FormatSize(f.Bytes)}，{f.Tables} 张表 {f.Views} 个视图，journal_mode={f.JournalMode}，SQLite {f.Version}");
            }
            var ver = conn.ServerVersion;
            return (true, string.IsNullOrEmpty(ver) ? "连接成功。" : $"连接成功。\n服务器版本: {ver}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async ValueTask DisposeAsync() => await CloseWhereAsync(_ => true);
}
