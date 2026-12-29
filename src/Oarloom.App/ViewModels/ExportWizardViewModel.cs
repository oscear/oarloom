using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oarloom.App.Services;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Drivers;
using Oarloom.Core.Export;

namespace Oarloom.App.ViewModels;

/// <summary>导出向导里的一项：一张表（可带筛选条件），或一条查询语句。</summary>
public partial class ExportItem : ObservableObject
{
    public required ConnectionProfile Profile { get; init; }
    public required string Database { get; init; }
    public string? Schema { get; init; }
    /// <summary>表名；导出查询结果时是结果页的标题，只用于起文件名。</summary>
    public required string Name { get; init; }
    public string Where { get; init; } = "";
    public string Order { get; init; } = "";
    /// <summary>非空时直接导出这条查询，不按表拼语句。</summary>
    public string? Sql { get; init; }

    [ObservableProperty] private bool _checked = true;
    [ObservableProperty] private string _fileName = "";
    [ObservableProperty] private string _state = "";

    public string SourceText => Sql is not null ? "查询结果" : Where.Length > 0 ? $"{Name}（带筛选条件）" : Name;
}

/// <summary>
/// 导出向导，步骤：①选格式 ②选表和目标文件 ③附加选项 ④开始（日志 + 进度）。
/// 每张表用独立连接流式导出，导出期间主界面照常可用。
/// </summary>
public partial class ExportWizardViewModel : ObservableObject
{
    private CancellationTokenSource? _cts;

    public ExportWizardViewModel(IEnumerable<ExportItem> items, string? folder = null)
    {
        foreach (var i in items) Items.Add(i);
        OutputFolder = folder ?? DefaultFolder();
        RenameFiles();
    }

    public IReadOnlyList<ExportFormat> Formats { get; } = Enum.GetValues<ExportFormat>();
    public IReadOnlyList<string> Delimiters { get; } = new[] { "逗号 (,)", "分号 (;)", "竖线 (|)", "制表符" };
    public ObservableCollection<ExportItem> Items { get; } = new();

    /// <summary>由视图注入：选择输出文件夹。</summary>
    public Func<string, Task<string?>>? PickFolder { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepTitle), nameof(IsStep0), nameof(IsStep1), nameof(IsStep2), nameof(IsStep3), nameof(CanBack), nameof(CanNext))]
    private int _step;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHeaderOption), nameof(ShowDelimiterOption), nameof(ShowBomOption), nameof(ShowSqlOption))]
    private ExportFormat _format = ExportFormat.Csv;

    [ObservableProperty] private string _outputFolder = "";
    [ObservableProperty] private bool _includeHeader = true;
    [ObservableProperty] private string _delimiter = "逗号 (,)";
    [ObservableProperty] private bool _utf8Bom = true;
    [ObservableProperty] private int _rowsPerInsert = 100;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanBack), nameof(CanNext))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand))]
    private bool _isRunning;

    [ObservableProperty] private bool _finished;
    [ObservableProperty] private string _log = "";
    [ObservableProperty] private string _progressText = "";

    public bool IsStep0 => Step == 0;
    public bool IsStep1 => Step == 1;
    public bool IsStep2 => Step == 2;
    public bool IsStep3 => Step == 3;
    public bool CanBack => Step > 0 && !IsRunning;
    public bool CanNext => Step < 3 && !IsRunning;

    public string StepTitle => Step switch
    {
        0 => "选择导出格式",
        1 => "选择要导出的对象和目标文件",
        2 => "设置附加选项",
        _ => "开始导出"
    };

    public bool ShowHeaderOption => Format is ExportFormat.Csv or ExportFormat.Txt or ExportFormat.Excel;
    public bool ShowDelimiterOption => Format == ExportFormat.Csv;
    public bool ShowBomOption => Format is ExportFormat.Csv or ExportFormat.Txt;
    public bool ShowSqlOption => Format == ExportFormat.Sql;

    partial void OnFormatChanged(ExportFormat value) => RenameFiles();

    /// <summary>换格式时把目标文件的扩展名一起换掉，保留用户改过的文件名主体。</summary>
    private void RenameFiles()
    {
        foreach (var item in Items)
        {
            var stem = string.IsNullOrEmpty(item.FileName) ? SafeFileName(item.Name) : Path.GetFileNameWithoutExtension(item.FileName);
            item.FileName = stem + Format.Extension();
        }
    }

    [RelayCommand]
    private void Next()
    {
        if (Step == 1 && !Items.Any(i => i.Checked)) { ProgressText = "至少勾选一个要导出的对象"; return; }
        if (Step < 3) Step++;
        ProgressText = "";
    }

    [RelayCommand]
    private void Back()
    {
        if (Step > 0) Step--;
    }

    [RelayCommand]
    private void SelectAll(bool value)
    {
        foreach (var i in Items) i.Checked = value;
    }

    [RelayCommand]
    private async Task BrowseFolderAsync()
    {
        if (PickFolder is null) return;
        var folder = await PickFolder(OutputFolder);
        if (!string.IsNullOrEmpty(folder)) OutputFolder = folder;
    }

    private bool CanStart() => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanStart))]
    public async Task StartAsync()
    {
        Step = 3;
        IsRunning = true;
        Finished = false;
        Log = "";
        _cts = new CancellationTokenSource();
        var total = Stopwatch.StartNew();
        int ok = 0, failed = 0;

        var options = new ExportOptions
        {
            IncludeHeader = IncludeHeader,
            Utf8Bom = Utf8Bom,
            RowsPerInsert = Math.Max(1, RowsPerInsert),
            Delimiter = Delimiter switch { "分号 (;)" => ";", "竖线 (|)" => "|", "制表符" => "\t", _ => "," }
        };

        try
        {
            Directory.CreateDirectory(OutputFolder);
            foreach (var item in Items.Where(i => i.Checked))
            {
                if (_cts.IsCancellationRequested) break;
                var path = Path.Combine(OutputFolder, item.FileName);
                item.State = "正在导出";
                Append($"[{DateTime.Now:HH:mm:ss}] 开始导出 {item.SourceText} → {path}");
                var sw = Stopwatch.StartNew();
                // 进度回调是异步投递到界面线程的，可能在导出结束后才到；结束后到达的一律丢弃，免得盖掉「完成」
                var itemDone = false;
                try
                {
                    var driver = DriverRegistry.Get(item.Profile.Engine);
                    var sql = item.Sql ?? driver.BuildSelectQuery(item.Schema, item.Name,
                        string.IsNullOrWhiteSpace(item.Where) ? null : item.Where,
                        string.IsNullOrWhiteSpace(item.Order) ? null : item.Order);

                    await using var conn = await ConnectionManager.OpenDedicatedAsync(item.Profile, item.Database, _cts.Token);
                    long rows;
                    // 先写临时文件，成功后再改名：中途取消或出错不会留下一个残缺的目标文件
                    var temp = path + ".part";
                    await using (var file = File.Create(temp))
                    await using (var writer = TableExporter.CreateWriter(Format, file, options, driver, item.Schema, item.Sql is null ? item.Name : "result"))
                    {
                        rows = await TableExporter.ExportQueryAsync(conn, sql, writer,
                            new Progress<long>(n =>
                            {
                                if (itemDone) return;
                                item.State = $"{n:N0} 行";
                                ProgressText = $"{item.Name}：已导出 {n:N0} 行";
                            }),
                            _cts.Token);
                    }
                    itemDone = true;
                    File.Move(temp, path, overwrite: true);

                    item.State = $"完成，{rows:N0} 行";
                    Append($"[{DateTime.Now:HH:mm:ss}] {item.Name}：{rows:N0} 行，耗时 {sw.Elapsed.TotalSeconds:F1} 秒");
                    ok++;
                }
                catch (OperationCanceledException)
                {
                    itemDone = true;
                    item.State = "已停止";
                    Append($"[{DateTime.Now:HH:mm:ss}] {item.Name}：已停止");
                    TryDelete(path + ".part");
                    break;
                }
                catch (Exception ex)
                {
                    itemDone = true;
                    item.State = "失败";
                    Append($"[{DateTime.Now:HH:mm:ss}] {item.Name}：失败 —— {ex.Message}");
                    TryDelete(path + ".part");
                    failed++;
                }
            }
        }
        catch (Exception ex)
        {
            Append($"无法写入目标文件夹：{ex.Message}");
            failed++;
        }
        finally
        {
            Append($"[{DateTime.Now:HH:mm:ss}] 结束：成功 {ok} 个，失败 {failed} 个，总耗时 {total.Elapsed.TotalSeconds:F1} 秒");
            ProgressText = failed == 0 && ok > 0 ? $"导出完成，文件在 {OutputFolder}" : $"成功 {ok} 个，失败 {failed} 个";
            IsRunning = false;
            Finished = true;
            _cts.Dispose();
            _cts = null;
        }
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void Stop() => _cts?.Cancel();

    private void Append(string line) => Log = Log.Length == 0 ? line : Log + Environment.NewLine + line;

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* 文件被占用时留给用户手动清理 */ }
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return cleaned.Length == 0 ? "export" : cleaned;
    }

    private static string DefaultFolder()
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return Path.Combine(string.IsNullOrEmpty(docs) ? Path.GetTempPath() : docs, "Oarloom 导出");
    }
}
