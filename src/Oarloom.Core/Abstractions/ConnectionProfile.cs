namespace Oarloom.Core.Abstractions;

/// <summary>
/// 一条保存下来的连接配置，对应左侧树的一个顶层连接节点。
/// 密码不在此明文落盘，由 Storage.ProfileStore 加密后另存。
/// </summary>
public sealed class ConnectionProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>连接名，显示在树上。</summary>
    public string Name { get; set; } = "";

    public DbEngine Engine { get; set; }

    public string Host { get; set; } = "localhost";
    public int Port { get; set; }
    public string User { get; set; } = "";

    /// <summary>仅在内存中持有；落盘走 ProfileStore 的加密通道。</summary>
    public string Password { get; set; } = "";
    public bool SavePassword { get; set; }

    /// <summary>初始库名；SQLite 下存数据库文件的绝对路径。</summary>
    public string Database { get; set; } = "";

    /// <summary>连接节点的颜色条，用来区分生产/测试环境，防止在生产库误操作。</summary>
    public string? ColorTag { get; set; }

    /// <summary>驱动级附加参数，原样拼进连接串，供各引擎的特殊选项使用。</summary>
    public Dictionary<string, string> Extra { get; set; } = new();

    public ConnectionProfile Clone() => new()
    {
        Id = Id, Name = Name, Engine = Engine, Host = Host, Port = Port,
        User = User, Password = Password, SavePassword = SavePassword, Database = Database, ColorTag = ColorTag,
        Extra = new Dictionary<string, string>(Extra)
    };
}
