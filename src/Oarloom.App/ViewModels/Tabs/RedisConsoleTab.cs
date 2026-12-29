using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oarloom.App.Services;
using Oarloom.Core.Abstractions;

namespace Oarloom.App.ViewModels.Tabs;

/// <summary>
/// Redis 命令行：输入命令回车执行，输出按 redis-cli 的样子排版。
/// 上下方向键翻历史命令。执行过的命令一并记进历史日志。
/// </summary>
public partial class RedisConsoleTab : TabBase
{
    private readonly ConnectionProfile _profile;
    private readonly int _db;
    private readonly List<string> _history = new();
    private int _historyIndex = -1;

    public RedisConsoleTab(ConnectionProfile profile, int db)
    {
        _profile = profile;
        _db = db;
        Title = $"命令行 db{db} @{profile.Name}";
        Output = $"已连接 {profile.Name} 的 db{db}，输入命令后回车执行，例如：\n  KEYS user:*\n  GET user:1\n  INFO server\n";
    }

    public override string Key => $"redis-console|{_profile.Id}|{_db}";
    public override string IconKey => "IcoQuery";
    public override string IconBrushKey => "IconQueryBrush";

    [ObservableProperty] private string _command = "";
    [ObservableProperty] private string _output = "";

    [RelayCommand]
    public async Task RunAsync()
    {
        var line = Command.Trim();
        if (line.Length == 0) return;
        _history.Add(line);
        _historyIndex = _history.Count;
        Append($"db{_db}> {line}");
        Command = "";
        var sw = Stopwatch.StartNew();
        try
        {
            var redis = await RedisConnections.GetAsync(_profile);
            var result = await redis.ExecuteAsync(_db, line);
            Append(result);
            HistoryLog.Add(_profile, $"db{_db}", line, sw.Elapsed);
        }
        catch (Exception ex)
        {
            var message = ex.GetBaseException().Message;
            Append("(error) " + message);
            HistoryLog.Add(_profile, $"db{_db}", line, sw.Elapsed, message);
        }
        StatusText = $"耗时 {sw.Elapsed.TotalMilliseconds:F0} ms";
    }

    [RelayCommand]
    private void Clear() => Output = "";

    /// <summary>上下方向键翻历史命令。</summary>
    public void HistoryStep(int delta)
    {
        if (_history.Count == 0) return;
        _historyIndex = Math.Clamp(_historyIndex + delta, 0, _history.Count);
        Command = _historyIndex >= _history.Count ? "" : _history[_historyIndex];
    }

    private void Append(string text) => Output = Output.Length == 0 ? text : Output + "\n" + text;
}
