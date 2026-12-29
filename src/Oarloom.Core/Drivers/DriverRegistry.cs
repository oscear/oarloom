using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Drivers;

/// <summary>引擎到驱动的唯一入口。新增数据库只改这里 + 加一个 IDbDriver 实现。</summary>
public static class DriverRegistry
{
    private static readonly Dictionary<DbEngine, IDbDriver> Map = new()
    {
        [DbEngine.MySql]      = new MySqlDriver(),
        [DbEngine.PostgreSql] = new PostgreSqlDriver(),
        [DbEngine.Dameng]     = new DamengDriver(),
        [DbEngine.Kingbase]   = new KingbaseDriver(),
        [DbEngine.Sqlite]     = new SqliteDriver(),
    };

    public static IDbDriver Get(DbEngine engine) =>
        Map.TryGetValue(engine, out var d) ? d : throw new NotSupportedException($"尚未支持的数据库类型: {engine}");

    public static IEnumerable<DbEngine> Supported => Map.Keys;
}
