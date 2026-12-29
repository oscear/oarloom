using System.Data.Common;
using System.Runtime.Loader;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Drivers;

/// <summary>复用 PostgreSQL 元数据查询。只有用户选择金仓时才解析程序目录下的可选驱动。</summary>
public sealed class KingbaseDriver : PostgreSqlDriver
{
    public const string DriverFileName = "Kdbndp.dll";
    public static string MissingDriverMessage =>
        $"请将已获授权且来源可信的 {DriverFileName} 放在程序目录，重启后再连接金仓。";
    private static string DriverPath => Path.Combine(AppContext.BaseDirectory, DriverFileName);
    public static bool IsDriverAvailable => File.Exists(DriverPath);
    public override DbEngine Engine => DbEngine.Kingbase;

    private static T Load<T>(string className) where T : class
    {
        if (!IsDriverAvailable) throw new InvalidOperationException(MissingDriverMessage);
        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(DriverPath);
        var type = assembly.GetType("Kdbndp." + className, throwOnError: true)!;
        return Activator.CreateInstance(type) as T
            ?? throw new InvalidOperationException("当前金仓驱动的版本不兼容。");
    }

    public override string BuildConnectionString(ConnectionProfile p)
    {
        var b = Load<DbConnectionStringBuilder>("KdbndpConnectionStringBuilder");
        b["Host"] = p.Host;
        b["Port"] = p.Port > 0 ? p.Port : 54321;
        b["Username"] = p.User;
        b["Password"] = p.Password;
        b["Database"] = string.IsNullOrEmpty(p.Database) ? "test" : p.Database;
        b["Timeout"] = 10;
        foreach (var kv in p.Extra) b[kv.Key] = kv.Value;
        return b.ConnectionString;
    }

    public override DbConnection CreateConnection(ConnectionProfile p)
    {
        var connectionString = BuildConnectionString(p);
        var connection = Load<DbConnection>("KdbndpConnection");
        connection.ConnectionString = connectionString;
        return connection;
    }
}
