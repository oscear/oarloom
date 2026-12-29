namespace Oarloom.Core.Abstractions;

/// <summary>支持的数据库类型。新增数据库时在此登记，并实现对应 IDbDriver。</summary>
public enum DbEngine
{
    MySql,
    PostgreSql,
    Dameng,
    Kingbase,
    Sqlite,
    /// <summary>Redis 不是关系库，走 Core/Redis 那一套，不实现 IDbDriver。</summary>
    Redis
}

public static class DbEngineInfo
{
    public static string DisplayName(this DbEngine e) => e switch
    {
        DbEngine.MySql      => "MySQL",
        DbEngine.PostgreSql => "PostgreSQL",
        DbEngine.Dameng     => "达梦 DM8",
        DbEngine.Kingbase   => "人大金仓 KingbaseES",
        DbEngine.Sqlite     => "SQLite",
        DbEngine.Redis      => "Redis",
        _ => e.ToString()
    };

    /// <summary>连接树上的默认端口，新建连接对话框用。</summary>
    public static int DefaultPort(this DbEngine e) => e switch
    {
        DbEngine.MySql      => 3306,
        DbEngine.PostgreSql => 5432,
        DbEngine.Dameng     => 5236,
        DbEngine.Kingbase   => 54321,
        DbEngine.Redis      => 6379,
        _ => 0
    };

    /// <summary>基于文件的库（SQLite）不需要主机/端口/账号，连接对话框据此切换布局。</summary>
    public static bool IsFileBased(this DbEngine e) => e == DbEngine.Sqlite;

    /// <summary>
    /// 该引擎是否用 schema 作为表的直接父级。
    /// MySQL/SQLite 里「库」即「表的容器」；PG/达梦/金仓 则是 库 &gt; 模式 &gt; 表 三层。
    /// 对象树的层级结构由此决定。
    /// </summary>
    public static bool HasSchemaLayer(this DbEngine e) =>
        e is DbEngine.PostgreSql or DbEngine.Dameng or DbEngine.Kingbase;

    /// <summary>键值库（Redis）：没有表、没有 SQL，界面走键浏览那一套。</summary>
    public static bool IsKeyValue(this DbEngine e) => e == DbEngine.Redis;
}
