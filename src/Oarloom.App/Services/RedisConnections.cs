using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Redis;

namespace Oarloom.App.Services;

/// <summary>
/// Redis 连接管理。和关系库不同，StackExchange.Redis 自己就是多路复用的：
/// 一个连接对象可以并发跑命令，所以一个连接配置只保留一个数据源，树、键列表、控制台共用。
/// </summary>
public static class RedisConnections
{
    private static readonly Dictionary<Guid, RedisDataSource> Sources = new();
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static bool IsOpen(Guid profileId)
    {
        lock (Sources) return Sources.TryGetValue(profileId, out var s) && s.IsConnected;
    }

    public static async Task<RedisDataSource> GetAsync(ConnectionProfile profile, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            if (Sources.TryGetValue(profile.Id, out var existing))
            {
                if (existing.IsConnected) return existing;
                Sources.Remove(profile.Id);
                await existing.DisposeAsync();
            }
            var source = await RedisDataSource.ConnectAsync(profile, ct);
            Sources[profile.Id] = source;
            return source;
        }
        finally { Gate.Release(); }
    }

    public static async Task CloseAsync(Guid profileId)
    {
        RedisDataSource? source;
        await Gate.WaitAsync();
        try
        {
            if (!Sources.Remove(profileId, out source)) return;
        }
        finally { Gate.Release(); }
        await source.DisposeAsync();
    }

    public static async Task CloseAllAsync()
    {
        List<RedisDataSource> all;
        await Gate.WaitAsync();
        try { all = new List<RedisDataSource>(Sources.Values); Sources.Clear(); }
        finally { Gate.Release(); }
        foreach (var s in all) await s.DisposeAsync();
    }
}
