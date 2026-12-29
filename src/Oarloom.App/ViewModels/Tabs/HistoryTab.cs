using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oarloom.App.Services;

namespace Oarloom.App.ViewModels.Tabs;

/// <summary>
/// 历史日志（Ctrl+L）：程序执行过的全部 SQL，按时间先后排列，可搜索、复制。
/// 默认只展示会话记录，显式启用文件历史后才加载当天文件。
/// </summary>
public partial class HistoryTab : TabBase
{
    private const long MaxLoadBytes = 4 * 1024 * 1024;
    /// <summary>(文本, 是否出错)。出错的条目才会在「只显示错误」时留下。</summary>
    private readonly List<(string Text, bool IsError)> _entries = new();

    public HistoryTab()
    {
        Title = "历史日志";
        if (HistoryLog.Persist) LoadToday();
        else foreach (var item in HistoryLog.Snapshot())
            _entries.Add((item.ToText().Trim(), item.IsError));
        HistoryLog.Added += OnAdded;
        Rebuild();
    }

    public bool HasHistoryFolder => HistoryLog.Persist;
    public override string Key => "history";
    public override string IconKey => "IcoQuery";
    public override string IconBrushKey => "IconQueryBrush";

    /// <summary>显示在只读编辑器里的文本。</summary>
    [ObservableProperty] private string _text = "";
    [ObservableProperty] private string _search = "";
    /// <summary>历史日志工具栏：自动换行、只显示错误、暂停。</summary>
    [ObservableProperty] private bool _wordWrap;
    [ObservableProperty] private bool _errorOnly;
    [ObservableProperty] private bool _paused;
    [ObservableProperty] private string _lastRefresh = "";

    partial void OnErrorOnlyChanged(bool value) => Rebuild();

    public int EntryCount => _entries.Count;

    partial void OnSearchChanged(string value) => Rebuild();

    private void LoadToday()
    {
        var file = Path.Combine(HistoryLog.Directory, $"{DateTime.Now:yyyy-MM-dd}.sql");
        if (!File.Exists(file)) return;
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length > MaxLoadBytes) fs.Seek(-MaxLoadBytes, SeekOrigin.End);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var content = reader.ReadToEnd();
            // 一条记录以「-- [时间]」开头；从中间截断读时丢掉开头不完整的那条
            var parts = content.Split("\n[", StringSplitOptions.None);
            for (var i = 0; i < parts.Length; i++)
            {
                var part = i == 0 ? parts[0] : "[" + parts[i];
                if (!part.StartsWith("[")) continue;
                var text = part.Trim();
                _entries.Add((text, text.Contains("\n错误: ", StringComparison.Ordinal)));
            }
        }
        catch (Exception ex)
        {
            StatusText = $"读取历史日志失败：{ex.Message}";
        }
    }

    private void OnAdded(HistoryEntry entry)
    {
        if (Paused) return;
        var text = entry.ToText().Trim();
        _entries.Add((text, entry.IsError));
        LastRefresh = $"最后刷新时间：{DateTime.Now:HH:mm:ss}";
        if (Matches(text, entry.IsError))
        {
            if (Search.Length == 0 && !ErrorOnly) Text = Text.Length == 0 ? text : Text + "\n\n" + text;
            else Rebuild();
        }
        OnPropertyChanged(nameof(EntryCount));
        StatusText = Status();
    }

    private bool Matches(string text, bool isError) =>
        (!ErrorOnly || isError) && (Search.Length == 0 || text.Contains(Search, StringComparison.OrdinalIgnoreCase));

    private void Rebuild()
    {
        var shown = _entries.Where(e => Matches(e.Text, e.IsError)).Select(e => e.Text).ToList();
        Text = string.Join("\n\n", shown);
        LastRefresh = $"最后刷新时间：{DateTime.Now:HH:mm:ss}";
        StatusText = shown.Count == _entries.Count ? Status() : $"显示 {shown.Count} 条（共 {_entries.Count} 条）";
    }

    private string Status() => $"共 {_entries.Count} 条";

    /// <summary>清空窗口（日志文件保留）。</summary>
    [RelayCommand]
    private void Clear()
    {
        _entries.Clear();
        HistoryLog.ClearMemory();
        Rebuild();
    }

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(HistoryLog.Directory);
            Process.Start(new ProcessStartInfo { FileName = HistoryLog.Directory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText = $"无法打开文件夹：{ex.Message}";
        }
    }

    public override System.Threading.Tasks.ValueTask DisposeAsync()
    {
        HistoryLog.Added -= OnAdded;
        return base.DisposeAsync();
    }
}
