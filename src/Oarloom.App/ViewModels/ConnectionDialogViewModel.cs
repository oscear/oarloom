using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oarloom.App.Services;
using Oarloom.Core.Abstractions;

namespace Oarloom.App.ViewModels;

/// <summary>新建/编辑连接对话框，即「新建连接」窗口。</summary>
public partial class ConnectionDialogViewModel : ObservableObject
{
    public IReadOnlyList<DbEngine> Engines { get; } =
        new[] { DbEngine.MySql, DbEngine.PostgreSql, DbEngine.Dameng, DbEngine.Kingbase, DbEngine.Sqlite, DbEngine.Redis };

    /// <summary>编辑已有连接时保留原 Id，树节点和已存配置才能对上。</summary>
    private readonly Guid? _editingId;
    private Dictionary<string, string> _extra = new();

    public ConnectionDialogViewModel() { }

    public ConnectionDialogViewModel(ConnectionProfile existing)
    {
        _editingId = existing.Id;
        Engine = existing.Engine;          // 先设引擎（会重置端口/用户默认值），再回填
        _extra = new(existing.Extra);
        Name = existing.Name;
        Host = existing.Host;
        Port = existing.Port.ToString();
        User = existing.User;
        Password = existing.Password;
        Database = existing.Database;
        SavePassword = existing.SavePassword;
    }

    public bool IsEditing => _editingId is not null;
    public string DialogTitle => IsEditing ? "编辑连接" : "新建连接";

    [ObservableProperty] private DbEngine _engine = DbEngine.MySql;
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _host = "localhost";
    [ObservableProperty] private string _port = "3306";
    [ObservableProperty] private string _user = "root";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string _database = "";
    [ObservableProperty] private bool _savePassword;

    [ObservableProperty] private string _testResult = "";
    [ObservableProperty] private bool _testOk;
    [ObservableProperty] private bool _isTesting;

    /// <summary>SQLite 只要一个文件路径，切换引擎时整块表单要跟着换。</summary>
    public bool IsFileBased => Engine.IsFileBased();
    public bool IsServerBased => !Engine.IsFileBased();

    /// <summary>SQLite 下「数据库」这一格的含义变成文件路径，标签也要跟着变。</summary>
    public string DatabaseLabel => Engine.IsFileBased() ? "数据库文件" : "初始数据库";

    /// <summary>Redis 的库固定是 db0~db15，连接时不用填初始库，这一行直接不显示。</summary>
    public bool HasInitialDatabase => !Engine.IsKeyValue();

    /// <summary>服务器型引擎才有「初始数据库」文本框；SQLite 那一行换成文件选择。</summary>
    public bool ShowInitialDatabase => IsServerBased && HasInitialDatabase;

    /// <summary>标题条下面那句提示，按引擎换说法。</summary>
    public string HintText => Engine.IsFileBased()
        ? "点「浏览」选择已有的 SQLite 数据库文件，或点「新建」创建一个空库。"
        : "填写服务器信息，建议先测试连接再保存。";

    /// <summary>
    /// 校验表单。返回 null 表示可以保存，否则是要提示给用户的原因。
    /// SQLite 只接受存在的文件，路径顺手规整成绝对路径（去引号、去空白）。
    /// </summary>
    public string? Validate()
    {
        if (!Engine.IsFileBased()) return null;
        var path = Oarloom.Core.Drivers.SqliteDriver.NormalizePath(Database);
        if (path.Length == 0) return "请选择 SQLite 数据库文件。";
        if (System.IO.Directory.Exists(path)) return $"这是一个文件夹，不是数据库文件：\n{path}";
        if (!System.IO.File.Exists(path)) return $"文件不存在：\n{path}\n\n要建一个新的空库请点「新建」。";
        Database = path;
        return null;
    }

    partial void OnEngineChanged(DbEngine value)
    {
        _extra.Clear();
        Password = "";
        SavePassword = false;
        Port = value.DefaultPort().ToString();
        User = value switch
        {
            DbEngine.MySql      => "root",
            DbEngine.PostgreSql => "postgres",
            DbEngine.Dameng     => "SYSDBA",
            DbEngine.Kingbase   => "system",
            _ => ""   // Redis 通常不用用户名，留空即可（6.0+ 的 ACL 用户可以自己填）
        };
        TestResult = "";
        OnPropertyChanged(nameof(IsFileBased));
        OnPropertyChanged(nameof(IsServerBased));
        OnPropertyChanged(nameof(DatabaseLabel));
        OnPropertyChanged(nameof(HasInitialDatabase));
        OnPropertyChanged(nameof(ShowInitialDatabase));
        OnPropertyChanged(nameof(HintText));
    }

    public ConnectionProfile ToProfile() => new()
    {
        Id = _editingId ?? Guid.NewGuid(),
        Name = string.IsNullOrWhiteSpace(Name)
            ? (Engine.IsFileBased() ? System.IO.Path.GetFileNameWithoutExtension(Database) : $"{Host}")
            : Name,
        Engine = Engine,
        Host = Host,
        Port = int.TryParse(Port, out var p) ? p : Engine.DefaultPort(),
        User = User,
        Password = IsServerBased ? Password : "",
        SavePassword = IsServerBased && SavePassword,
        Extra = new(_extra),
        Database = Engine.IsFileBased() ? Oarloom.Core.Drivers.SqliteDriver.NormalizePath(Database) : Database
    };

    [RelayCommand]
    public async Task TestAsync()
    {
        if (Validate() is { } problem)
        {
            TestOk = false;
            TestResult = problem.Replace("\n", " ");
            return;
        }
        IsTesting = true;
        TestResult = "正在连接…";
        try
        {
            var (ok, msg) = await ConnectionManager.TestAsync(ToProfile());
            TestOk = ok;
            TestResult = msg;
        }
        finally { IsTesting = false; }
    }
}
