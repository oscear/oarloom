using System.Globalization;
using System.Net;
using System.Text;
using Oarloom.Core.Abstractions;
using StackExchange.Redis;

namespace Oarloom.Core.Redis;

/// <summary>
/// 一个键的概要：类型、剩余存活时间、元素个数（字符串是字节长度）、值预览和占用字节数。
/// 预览和占用对应键列表的列：键 / 类型 / 值 / 大小。
/// </summary>
public sealed record RedisKeyInfo(string Key, string Type, TimeSpan? Ttl, long Length, string Preview = "", long Bytes = -1);

/// <summary>值里的一项：哈希是字段 + 值，列表是下标 + 值，有序集是成员 + 分值。</summary>
public sealed record RedisEntry(string Field, string Value, double? Score);

/// <summary>读一个键的值：字符串放 Text，其余类型放 Entries；Cursor 非 0 表示还有下一批。</summary>
public sealed record RedisValuePage(string Type, string? Text, IReadOnlyList<RedisEntry> Entries, long Cursor, long Total);

/// <summary>
/// Redis 数据源。Redis 不是关系库，套不进 IDbDriver 那套（库 → 表 → 行），所以单独一层：
/// 库是 0~N 号数据库，对象是键，值按五种结构分别读写。键一律用 SCAN 游标分批取，
/// 再大的库也不会一次性拉回来（KEYS * 会阻塞服务端，任何时候都不用）。
/// </summary>
public sealed class RedisDataSource : IAsyncDisposable
{
    private readonly ConnectionMultiplexer _mux;
    private readonly EndPoint _endpoint;

    private RedisDataSource(ConnectionMultiplexer mux)
    {
        _mux = mux;
        _endpoint = mux.GetEndPoints()[0];
    }

    public static string BuildConfiguration(ConnectionProfile profile)
    {
        var options = new ConfigurationOptions
        {
            EndPoints = { { string.IsNullOrWhiteSpace(profile.Host) ? "127.0.0.1" : profile.Host, profile.Port <= 0 ? 6379 : profile.Port } },
            AbortOnConnectFail = false,
            ConnectTimeout = 8000,
            SyncTimeout = 15000,
            ConnectRetry = 1,
            AllowAdmin = true,          // INFO、CONFIG GET、DBSIZE 需要
            ClientName = "Oarloom"
        };
        if (!string.IsNullOrEmpty(profile.User)) options.User = profile.User;
        if (!string.IsNullOrEmpty(profile.Password)) options.Password = profile.Password;
        if (profile.Extra.TryGetValue("ssl", out var ssl) && ssl == "1") options.Ssl = true;
        return options.ToString();
    }

    public static async Task<RedisDataSource> ConnectAsync(ConnectionProfile profile, CancellationToken ct = default)
    {
        var mux = await ConnectionMultiplexer.ConnectAsync(BuildConfiguration(profile)).WaitAsync(ct);
        if (!mux.IsConnected)
        {
            await mux.DisposeAsync();
            throw new InvalidOperationException("连接不上 Redis，请检查主机、端口和密码。");
        }
        return new RedisDataSource(mux);
    }

    public bool IsConnected => _mux.IsConnected;

    private IServer Server => _mux.GetServer(_endpoint);

    /// <summary>库列表：编号 + 键数。库数量取 CONFIG GET databases，取不到就按 16。</summary>
    public async Task<IReadOnlyList<(int Index, long Keys)>> ListDatabasesAsync(CancellationToken ct = default)
    {
        var count = 16;
        try
        {
            var config = await Server.ConfigGetAsync("databases");
            if (config.Length > 0 && int.TryParse(config[0].Value, out var n) && n > 0) count = n;
        }
        catch (Exception)
        {
            // 有些托管的 Redis 禁用了 CONFIG，按默认 16 个库处理
        }

        var sizes = new Dictionary<int, long>();
        try
        {
            // INFO keyspace 一次拿到所有库的键数，比逐库 DBSIZE 快
            var info = await Server.InfoAsync("keyspace");
            foreach (var group in info)
                foreach (var item in group)
                {
                    if (!item.Key.StartsWith("db", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!int.TryParse(item.Key[2..], out var idx)) continue;
                    var keys = item.Value.Split(',').FirstOrDefault(p => p.StartsWith("keys="));
                    if (keys is not null && long.TryParse(keys[5..], out var k)) sizes[idx] = k;
                }
        }
        catch (Exception)
        {
            // 拿不到就显示 0，展开库时再看
        }

        return Enumerable.Range(0, count).Select(i => (i, sizes.TryGetValue(i, out var k) ? k : 0L)).ToList();
    }

    public async Task<long> DatabaseSizeAsync(int db, CancellationToken ct = default)
    {
        try { return await Server.DatabaseSizeAsync(db); }
        catch (Exception) { return -1; }
    }

    /// <summary>
    /// 按游标扫一批键。pattern 用 Redis 的通配（user:* 、*abc*），空表示全部。
    /// 返回的 cursor 为 0 表示扫完了。
    /// </summary>
    public async Task<(IReadOnlyList<RedisKeyInfo> Keys, long Cursor)> ScanAsync(
        int db, string pattern, long cursor, int count, bool withDetails = true, CancellationToken ct = default)
    {
        var database = _mux.GetDatabase(db);
        var match = string.IsNullOrWhiteSpace(pattern) ? "*" : pattern;
        var result = await database.ExecuteAsync("SCAN", cursor.ToString(CultureInfo.InvariantCulture), "MATCH", match, "COUNT", count);
        var parts = (RedisResult[])result!;
        var next = long.Parse((string)parts[0]!, CultureInfo.InvariantCulture);
        var names = ((RedisResult[])parts[1]!).Select(r => (string)r!).ToList();

        if (!withDetails)
            return (names.Select(n => new RedisKeyInfo(n, "", null, -1)).ToList(), next);

        // 每个键要问类型、TTL、长度、占用和预览，串行发会很慢；
        // StackExchange.Redis 是多路复用的，一起发出去让它自己打包成流水线。
        ct.ThrowIfCancellationRequested();
        var described = await Task.WhenAll(names.Select(n => DescribeAsync(db, n, ct)));
        return (described, next);
    }

    /// <summary>一个键的类型、TTL、长度、占用字节数和值预览。</summary>
    public async Task<RedisKeyInfo> DescribeAsync(int db, string key, CancellationToken ct = default)
    {
        var database = _mux.GetDatabase(db);
        var type = await database.KeyTypeAsync(key);
        var ttlTask = database.KeyTimeToLiveAsync(key);
        var bytesTask = MemoryUsageAsync(database, key);
        var lengthTask = LengthAsync(database, key, type);
        var previewTask = PreviewAsync(database, key, type);
        await Task.WhenAll(ttlTask, bytesTask, lengthTask, previewTask);
        return new RedisKeyInfo(key, TypeName(type), ttlTask.Result, lengthTask.Result, previewTask.Result, bytesTask.Result);
    }

    private static async Task<long> LengthAsync(IDatabase database, string key, RedisType type)
    {
        try
        {
            return type switch
            {
                RedisType.String => await database.StringLengthAsync(key),
                RedisType.List => await database.ListLengthAsync(key),
                RedisType.Set => await database.SetLengthAsync(key),
                RedisType.SortedSet => await database.SortedSetLengthAsync(key),
                RedisType.Hash => await database.HashLengthAsync(key),
                RedisType.Stream => await database.StreamLengthAsync(key),
                _ => -1
            };
        }
        catch (Exception) { return -1; }
    }

    /// <summary>键占多少字节。老版本或精简实现没有 MEMORY USAGE，取不到就显示空。</summary>
    private static async Task<long> MemoryUsageAsync(IDatabase database, string key)
    {
        try
        {
            var result = await database.ExecuteAsync("MEMORY", "USAGE", key);
            return result is null || result.IsNull ? -1 : (long)result;
        }
        catch (Exception) { return -1; }
    }

    /// <summary>
    /// 值预览：键列表里「值」那一列，字符串直接显示，集合类显示成 [a, b, c]。
    /// 只取头几项，再大的键也不会因为列表要显示而被整个拉回来。
    /// </summary>
    private static async Task<string> PreviewAsync(IDatabase database, string key, RedisType type)
    {
        const int take = 8;
        const int maxLength = 120;
        try
        {
            string text = type switch
            {
                RedisType.String => ((string?)await database.StringGetAsync(key)) ?? "",
                RedisType.List => Join((await database.ListRangeAsync(key, 0, take - 1)).Select(v => (string?)v ?? "")),
                RedisType.Set => Join((await database.SetRandomMembersAsync(key, take)).Select(v => (string?)v ?? "")),
                RedisType.SortedSet => Join((await database.SortedSetRangeByRankWithScoresAsync(key, 0, take - 1))
                    .Select(e => $"{(string?)e.Element}:{e.Score.ToString(CultureInfo.InvariantCulture)}")),
                RedisType.Hash => Join((await database.HashGetAllAsync(key)).Take(take)
                    .Select(e => $"{(string?)e.Name}:{(string?)e.Value}")),
                _ => ""
            };
            text = text.ReplaceLineEndings(" ");
            return text.Length > maxLength ? text[..maxLength] + "…" : text;
        }
        catch (Exception) { return ""; }

        static string Join(IEnumerable<string> items) => "[" + string.Join(", ", items) + "]";
    }

    public static string TypeName(RedisType type) => type switch
    {
        RedisType.String => "string",
        RedisType.List => "list",
        RedisType.Set => "set",
        RedisType.SortedSet => "zset",
        RedisType.Hash => "hash",
        RedisType.Stream => "stream",
        RedisType.None => "none",
        _ => type.ToString().ToLowerInvariant()
    };

    /// <summary>读一个键的值。列表 / 哈希 / 集合 / 有序集按 offset 分批，字符串一次读完。</summary>
    public async Task<RedisValuePage> ReadAsync(int db, string key, long offset, int count, CancellationToken ct = default)
    {
        var database = _mux.GetDatabase(db);
        var type = await database.KeyTypeAsync(key);
        switch (type)
        {
            case RedisType.String:
            {
                var value = await database.StringGetAsync(key);
                return new RedisValuePage("string", value.IsNull ? null : value.ToString(), Array.Empty<RedisEntry>(), 0, value.IsNull ? 0 : ((string)value!).Length);
            }
            case RedisType.List:
            {
                var total = await database.ListLengthAsync(key);
                var items = await database.ListRangeAsync(key, offset, offset + count - 1);
                var entries = items.Select((v, i) => new RedisEntry((offset + i).ToString(CultureInfo.InvariantCulture), v.ToString(), null)).ToList();
                return new RedisValuePage("list", null, entries, offset + items.Length < total ? offset + items.Length : 0, total);
            }
            case RedisType.Hash:
            {
                var total = await database.HashLengthAsync(key);
                var items = await database.HashGetAllAsync(key);
                var entries = items.Skip((int)offset).Take(count).Select(e => new RedisEntry(e.Name.ToString(), e.Value.ToString(), null)).ToList();
                return new RedisValuePage("hash", null, entries, offset + entries.Count < total ? offset + entries.Count : 0, total);
            }
            case RedisType.Set:
            {
                var total = await database.SetLengthAsync(key);
                var items = await database.SetMembersAsync(key);
                var entries = items.Skip((int)offset).Take(count).Select(v => new RedisEntry("", v.ToString(), null)).ToList();
                return new RedisValuePage("set", null, entries, offset + entries.Count < total ? offset + entries.Count : 0, total);
            }
            case RedisType.SortedSet:
            {
                var total = await database.SortedSetLengthAsync(key);
                var items = await database.SortedSetRangeByRankWithScoresAsync(key, offset, offset + count - 1);
                var entries = items.Select(e => new RedisEntry("", e.Element.ToString(), e.Score)).ToList();
                return new RedisValuePage("zset", null, entries, offset + entries.Count < total ? offset + entries.Count : 0, total);
            }
            case RedisType.Stream:
            {
                var total = await database.StreamLengthAsync(key);
                var items = await database.StreamRangeAsync(key, count: count);
                var entries = items.Select(e => new RedisEntry(e.Id.ToString(),
                    string.Join(", ", e.Values.Select(v => $"{v.Name}={v.Value}")), null)).ToList();
                return new RedisValuePage("stream", null, entries, 0, total);
            }
            default:
                return new RedisValuePage(TypeName(type), null, Array.Empty<RedisEntry>(), 0, 0);
        }
    }

    // ---------------- 写 ----------------

    public Task SetStringAsync(int db, string key, string value) => _mux.GetDatabase(db).StringSetAsync(key, value);
    public Task HashSetAsync(int db, string key, string field, string value) => _mux.GetDatabase(db).HashSetAsync(key, field, value);
    public Task<bool> HashDeleteAsync(int db, string key, string field) => _mux.GetDatabase(db).HashDeleteAsync(key, field);
    public Task ListSetAsync(int db, string key, long index, string value) => _mux.GetDatabase(db).ListSetByIndexAsync(key, index, value);
    public Task<long> ListPushAsync(int db, string key, string value) => _mux.GetDatabase(db).ListRightPushAsync(key, value);
    public Task<bool> SetAddAsync(int db, string key, string value) => _mux.GetDatabase(db).SetAddAsync(key, value);
    public Task<bool> SetRemoveAsync(int db, string key, string value) => _mux.GetDatabase(db).SetRemoveAsync(key, value);
    public Task<bool> SortedSetAddAsync(int db, string key, string member, double score) => _mux.GetDatabase(db).SortedSetAddAsync(key, member, score);
    public Task<bool> SortedSetRemoveAsync(int db, string key, string member) => _mux.GetDatabase(db).SortedSetRemoveAsync(key, member);
    public Task<bool> DeleteAsync(int db, string key) => _mux.GetDatabase(db).KeyDeleteAsync(key);
    public Task<bool> RenameAsync(int db, string key, string newKey) => _mux.GetDatabase(db).KeyRenameAsync(key, newKey);
    public Task<bool> ExpireAsync(int db, string key, TimeSpan? ttl) => _mux.GetDatabase(db).KeyExpireAsync(key, ttl);
    public Task<bool> ExistsAsync(int db, string key) => _mux.GetDatabase(db).KeyExistsAsync(key);

    /// <summary>新建键：按类型给一个初值。</summary>
    public async Task CreateAsync(int db, string key, string type, string value)
    {
        var database = _mux.GetDatabase(db);
        switch (type.ToLowerInvariant())
        {
            case "list": await database.ListRightPushAsync(key, value); break;
            case "set": await database.SetAddAsync(key, value); break;
            case "zset": await database.SortedSetAddAsync(key, value, 0); break;
            case "hash": await database.HashSetAsync(key, "field1", value); break;
            default: await database.StringSetAsync(key, value); break;
        }
    }

    // ---------------- 控制台 ----------------

    /// <summary>执行一条原始命令（控制台用）。返回按 redis-cli 的风格排版的文本。</summary>
    public async Task<string> ExecuteAsync(int db, string commandLine, CancellationToken ct = default)
    {
        var parts = SplitCommand(commandLine);
        if (parts.Count == 0) return "";
        var database = _mux.GetDatabase(db);
        var result = await database.ExecuteAsync(parts[0], parts.Skip(1).Cast<object>().ToArray());
        return Format(result, 0);
    }

    /// <summary>按空白拆命令，支持用引号包住带空格的参数。</summary>
    public static List<string> SplitCommand(string line)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        char? quote = null;
        foreach (var c in line.Trim())
        {
            if (quote is not null)
            {
                if (c == quote) { quote = null; continue; }
                sb.Append(c);
            }
            else if (c is '"' or '\'') quote = c;
            else if (char.IsWhiteSpace(c))
            {
                if (sb.Length > 0) { parts.Add(sb.ToString()); sb.Clear(); }
            }
            else sb.Append(c);
        }
        if (sb.Length > 0) parts.Add(sb.ToString());
        return parts;
    }

    private static string Format(RedisResult? result, int depth)
    {
        if (result is null || result.IsNull) return "(nil)";
        if (result.Resp2Type == ResultType.Array)
        {
            var items = (RedisResult[])result!;
            if (items.Length == 0) return "(empty array)";
            var indent = new string(' ', depth * 2);
            return string.Join("\n", items.Select((r, i) => $"{indent}{i + 1}) {Format(r, depth + 1)}"));
        }
        if (result.Resp2Type == ResultType.Integer) return "(integer) " + ((long)result).ToString(CultureInfo.InvariantCulture);
        var text = (string)result!;
        if (text is null) return "(nil)";
        // redis-cli 的规矩：状态回复（OK、PONG）原样显示，取到的值（bulk string）加引号
        return result.Resp2Type == ResultType.SimpleString ? text : "\"" + Escape(text) + "\"";
    }

    /// <summary>值里的引号、反斜杠和换行按 redis-cli 的样子转义，免得多行值把输出撑乱。</summary>
    private static string Escape(string text) =>
        text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");

    public async Task<string> InfoAsync(string? section = null)
    {
        var groups = await Server.InfoAsync(section);
        var sb = new StringBuilder();
        foreach (var g in groups)
        {
            sb.AppendLine($"# {g.Key}");
            foreach (var item in g) sb.AppendLine($"{item.Key}: {item.Value}");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public ValueTask DisposeAsync() => _mux.DisposeAsync();
}
