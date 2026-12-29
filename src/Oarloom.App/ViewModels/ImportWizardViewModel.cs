using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oarloom.App.Services;
using Oarloom.App.ViewModels.Tabs;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Drivers;
using Oarloom.Core.Import;

namespace Oarloom.App.ViewModels;

public enum ImportFileFormat { Csv, Txt, Excel }

/// <summary>字段映射里的一行：源字段 → 目标字段（空表示忽略）。</summary>
public partial class ImportFieldRow : ObservableObject
{
    public const string Ignore = "（忽略）";

    public required int SourceIndex { get; init; }
    public required string SourceName { get; init; }
    public string Sample { get; init; } = "";

    [ObservableProperty] private string _target = Ignore;
    [ObservableProperty] private bool _isKey;
    /// <summary>新建表时的字段类型（推断结果，可改）。</summary>
    [ObservableProperty] private string _type = "";

    public IReadOnlyList<string> TargetChoices { get; set; } = Array.Empty<string>();
    public bool IsIgnored => Target is Ignore or "";

    partial void OnTargetChanged(string value) => OnPropertyChanged(nameof(IsIgnored));
}

/// <summary>
/// 导入向导，步骤：①格式与文件 ②分隔符 / 字段名行 / 数据行范围（带预览）③目标表（已有 / 新建）
/// ④字段映射（按名称 / 按位置匹配，勾选主键）⑤导入模式 ⑥开始（进度 + 日志）。
/// </summary>
public partial class ImportWizardViewModel : ObservableObject
{
    private readonly ConnectionProfile _profile;
    private readonly IDbDriver _driver;
    private CancellationTokenSource? _cts;

    public ImportWizardViewModel(ConnectionProfile profile, string database, string? schema, IReadOnlyList<string> tables, string? targetTable)
    {
        _profile = profile;
        _driver = DriverRegistry.Get(profile.Engine);
        Database = database;
        Schema = schema;
        foreach (var t in tables) ExistingTables.Add(t);
        SelectedTable = targetTable ?? tables.FirstOrDefault();
        UseExistingTable = targetTable is not null || tables.Count > 0;
    }

    public string Database { get; }
    public string? Schema { get; }
    public string TargetScope => Schema is null ? $"{_profile.Name} / {Database}" : $"{_profile.Name} / {Database} / {Schema}";

    /// <summary>由 MainViewModel 注入：读目标表结构（走元数据会话）。</summary>
    public Func<string, Task<TableDefinition>>? DescribeTable { get; set; }
    /// <summary>由视图注入：选择源文件。</summary>
    public Func<ImportFileFormat, Task<string?>>? PickFile { get; set; }
    /// <summary>导入结束后回调（刷新树、重新载入数据页）。</summary>
    public Action<string>? Completed { get; set; }

    // ================= 步骤 =================

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepTitle), nameof(IsStep0), nameof(IsStep1), nameof(IsStep2), nameof(IsStep3), nameof(IsStep4), nameof(IsStep5), nameof(CanBack), nameof(CanNext))]
    private int _step;

    public bool IsStep0 => Step == 0;
    public bool IsStep1 => Step == 1;
    public bool IsStep2 => Step == 2;
    public bool IsStep3 => Step == 3;
    public bool IsStep4 => Step == 4;
    public bool IsStep5 => Step == 5;
    public bool CanBack => Step > 0 && !IsRunning;
    public bool CanNext => Step < 5 && !IsRunning;

    public string StepTitle => Step switch
    {
        0 => "第 1 步（共 6 步）：选择导入格式和源文件",
        1 => "第 2 步（共 6 步）：设置分隔符和数据行",
        2 => "第 3 步（共 6 步）：选择目标表",
        3 => "第 4 步（共 6 步）：设置字段映射",
        4 => "第 5 步（共 6 步）：选择导入模式",
        _ => "第 6 步（共 6 步）：开始导入"
    };

    [ObservableProperty] private string _error = "";

    [RelayCommand]
    public async Task NextAsync()
    {
        Error = "";
        switch (Step)
        {
            case 0:
                if (!File.Exists(FilePath)) { Error = "请选择存在的源文件"; return; }
                if (!await LoadPreviewAsync()) return;
                break;
            case 1:
                if (!await LoadPreviewAsync()) return;
                if (SourceColumns.Count == 0) { Error = "没有读到任何字段，请检查分隔符和字段名行"; return; }
                break;
            case 2:
                if (UseExistingTable && string.IsNullOrEmpty(SelectedTable)) { Error = "请选择目标表"; return; }
                if (!UseExistingTable && string.IsNullOrWhiteSpace(NewTableName)) { Error = "请输入新表名"; return; }
                if (!await BuildFieldRowsAsync()) return;
                break;
            case 3:
                if (Fields.All(f => f.IsIgnored)) { Error = "至少映射一个字段"; return; }
                var dup = Fields.Where(f => !f.IsIgnored).GroupBy(f => f.Target, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
                if (dup is not null) { Error = $"目标字段「{dup.Key}」被映射了多次"; return; }
                OnPropertyChanged(nameof(HasKey));
                if (!HasKey && Mode.NeedsKey()) Mode = ImportMode.Append;
                break;
        }
        Step++;
    }

    [RelayCommand]
    private void Back()
    {
        Error = "";
        if (Step > 0) Step--;
    }

    // ================= ① 格式与文件 =================

    public IReadOnlyList<ImportFileFormat> Formats { get; } = Enum.GetValues<ImportFileFormat>();
    [ObservableProperty] private ImportFileFormat _format = ImportFileFormat.Csv;
    [ObservableProperty] private string _filePath = "";
    public IReadOnlyList<string> Encodings => TextEncodings.Names;
    [ObservableProperty] private string _encoding = TextEncodings.Auto;

    public bool IsText => Format != ImportFileFormat.Excel;
    public bool IsExcel => Format == ImportFileFormat.Excel;

    partial void OnFormatChanged(ImportFileFormat value)
    {
        OnPropertyChanged(nameof(IsText));
        OnPropertyChanged(nameof(IsExcel));
        Delimiter = value == ImportFileFormat.Txt ? "制表符" : "逗号 (,)";
    }

    /// <summary>选了文件后按扩展名自动切格式。</summary>
    partial void OnFilePathChanged(string value)
    {
        var ext = Path.GetExtension(value).ToLowerInvariant();
        if (ext == ".xlsx") Format = ImportFileFormat.Excel;
        else if (ext == ".txt" || ext == ".tsv") Format = ImportFileFormat.Txt;
        else if (ext == ".csv") Format = ImportFileFormat.Csv;
    }

    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (PickFile is null) return;
        var path = await PickFile(Format);
        if (!string.IsNullOrEmpty(path)) FilePath = path;
    }

    // ================= ② 分隔符与数据行 =================

    public IReadOnlyList<string> Delimiters { get; } = ["逗号 (,)", "制表符", "分号 (;)", "竖线 (|)", "空格"];
    public IReadOnlyList<string> Qualifiers { get; } = ["双引号 (\")", "单引号 (')", "无"];
    [ObservableProperty] private string _delimiter = "逗号 (,)";
    [ObservableProperty] private string _qualifier = "双引号 (\")";
    public ObservableCollection<string> Sheets { get; } = new();
    [ObservableProperty] private string? _sheet;
    /// <summary>字段名所在行（从 1 开始，0 表示没有字段名行）。</summary>
    [ObservableProperty] private int _headerRow = 1;
    [ObservableProperty] private int _firstDataRow = 2;
    /// <summary>最后一个数据行，0 表示到文件末尾。</summary>
    [ObservableProperty] private int _lastDataRow;
    [ObservableProperty] private bool _emptyAsNull = true;
    [ObservableProperty] private string _previewInfo = "";

    partial void OnHeaderRowChanged(int value)
    {
        if (FirstDataRow <= value) FirstDataRow = value + 1;
    }

    public IReadOnlyList<ResultColumn> PreviewColumns { get; private set; } = Array.Empty<ResultColumn>();
    public ObservableCollection<GridRow> PreviewRows { get; } = new();
    public List<string> SourceColumns { get; } = new();

    private IRecordSource OpenSource() => Format == ImportFileFormat.Excel
        ? new XlsxRecordSource(FilePath)
        : new CsvRecordSource(FilePath, new CsvOptions
        {
            Encoding = Encoding,
            Delimiter = Delimiter switch { "制表符" => '\t', "分号 (;)" => ';', "竖线 (|)" => '|', "空格" => ' ', _ => ',' },
            Qualifier = Qualifier switch { "单引号 (')" => '\'', "无" => '\0', _ => '"' }
        });

    /// <summary>按当前设置读出的数据行（带源文件里的记录序号），导入和预览共用。</summary>
    private IEnumerable<(long Row, string?[] Values)> DataRows(IRecordSource source, string? sheet, int firstDataRow, int lastDataRow)
    {
        long index = 0;
        foreach (var row in source.ReadRows(sheet ?? source.Sheets.FirstOrDefault() ?? ""))
        {
            index++;
            if (index < Math.Max(1, firstDataRow)) continue;
            if (lastDataRow > 0 && index > lastDataRow) yield break;
            if (row.Length == 0 || row.All(string.IsNullOrEmpty)) continue;
            yield return (index, row);
        }
    }

    private async Task<bool> LoadPreviewAsync()
    {
        try
        {
            // 界面上的设置先取出来，后台线程里不碰可绑定属性
            var (wantedSheet, headerRow, firstDataRow, lastDataRow) = (Sheet, HeaderRow, FirstDataRow, LastDataRow);
            var result = await Task.Run(() =>
            {
                using var source = OpenSource();
                var sheets = source.Sheets.ToList();
                var sheet = wantedSheet is not null && sheets.Contains(wantedSheet) ? wantedSheet : sheets.FirstOrDefault();
                string?[]? header = null;
                if (headerRow > 0)
                    header = source.ReadRows(sheet ?? "").Skip(headerRow - 1).FirstOrDefault();
                var rows = DataRows(source, sheet, firstDataRow, lastDataRow).Take(100).Select(r => r.Values).ToList();
                return (sheets, sheet, header, rows, encoding: (source as CsvRecordSource)?.DetectedEncoding);
            });

            if (Sheets.Count != result.sheets.Count || !Sheets.SequenceEqual(result.sheets))
            {
                Sheets.Clear();
                foreach (var s in result.sheets) Sheets.Add(s);
            }
            Sheet = result.sheet;

            var width = Math.Max(result.header?.Length ?? 0, result.rows.Count == 0 ? 0 : result.rows.Max(r => r.Length));
            SourceColumns.Clear();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < width; i++)
            {
                var name = result.header is not null && i < result.header.Length && !string.IsNullOrWhiteSpace(result.header[i])
                    ? result.header[i]!.Trim() : $"字段{i + 1}";
                var unique = name;
                for (var n = 2; !used.Add(unique); n++) unique = $"{name}_{n}";
                SourceColumns.Add(unique);
            }
            PreviewColumns = SourceColumns.Select(c => new ResultColumn(c, "text", typeof(string), null)).ToList();
            OnPropertyChanged(nameof(PreviewColumns));
            PreviewRows.Clear();
            foreach (var r in result.rows.Take(50))
                PreviewRows.Add(new GridRow(Enumerable.Range(0, width).Select(i => i < r.Length ? (object?)r[i] : null).ToArray()));
            _sampleRows = result.rows;
            PreviewInfo = $"{SourceColumns.Count} 个字段，预览前 {PreviewRows.Count} 行" + (result.encoding is null ? "" : $"，编码 {result.encoding}");
            return true;
        }
        catch (Exception ex)
        {
            Error = $"读取源文件失败：{ex.GetBaseException().Message}";
            AppLog.Error("导入向导读取文件", ex);
            return false;
        }
    }

    private List<string?[]> _sampleRows = new();

    [RelayCommand]
    private Task RefreshPreviewAsync() => LoadPreviewAsync();

    // ================= ③ 目标表 =================

    public ObservableCollection<string> ExistingTables { get; } = new();
    [ObservableProperty] private bool _useExistingTable = true;
    [ObservableProperty] private string? _selectedTable;
    [ObservableProperty] private string _newTableName = "";
    private TableDefinition? _targetDefinition;

    public string TargetTable => UseExistingTable ? SelectedTable ?? "" : NewTableName.Trim();

    partial void OnFilePathChanging(string value)
    {
        if (string.IsNullOrEmpty(NewTableName) || NewTableName == Path.GetFileNameWithoutExtension(FilePath))
            NewTableName = Path.GetFileNameWithoutExtension(value);
    }

    // ================= ④ 字段映射 =================

    public ObservableCollection<ImportFieldRow> Fields { get; } = new();
    public bool HasKey => Fields.Any(f => f.IsKey && !f.IsIgnored);

    private async Task<bool> BuildFieldRowsAsync()
    {
        Fields.Clear();
        _targetDefinition = null;
        List<string> targets;
        if (UseExistingTable)
        {
            if (DescribeTable is null) return false;
            try
            {
                _targetDefinition = await DescribeTable(SelectedTable!);
            }
            catch (Exception ex)
            {
                Error = $"读取目标表结构失败：{ex.GetBaseException().Message}";
                return false;
            }
            targets = _targetDefinition.Columns.Select(c => c.Name).ToList();
        }
        else
        {
            targets = SourceColumns.ToList();
        }

        var choices = new List<string> { ImportFieldRow.Ignore };
        choices.AddRange(targets);
        for (var i = 0; i < SourceColumns.Count; i++)
        {
            var samples = _sampleRows.Select(r => i < r.Length ? r[i] : null).ToList();
            var row = new ImportFieldRow
            {
                SourceIndex = i,
                SourceName = SourceColumns[i],
                Sample = samples.FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "",
                TargetChoices = choices,
                Type = UseExistingTable ? "" : DataImporter.InferType(_profile.Engine, samples)
            };
            Fields.Add(row);
        }
        MatchByName();
        if (UseExistingTable)
            foreach (var f in Fields)
                f.IsKey = !f.IsIgnored && _targetDefinition!.Columns.Any(c => c.IsPrimaryKey && string.Equals(c.Name, f.Target, StringComparison.OrdinalIgnoreCase));
        OnPropertyChanged(nameof(IsNewTable));
        return true;
    }

    public bool IsNewTable => !UseExistingTable;

    /// <summary>按名称匹配：忽略大小写、下划线、连字符和空格。</summary>
    [RelayCommand]
    public void MatchByName()
    {
        static string Norm(string s) => new string(s.Where(c => c is not ('_' or '-' or ' ')).ToArray()).ToLowerInvariant();
        foreach (var f in Fields)
        {
            var exact = f.TargetChoices.Skip(1).FirstOrDefault(t => string.Equals(t, f.SourceName, StringComparison.OrdinalIgnoreCase));
            f.Target = exact ?? f.TargetChoices.Skip(1).FirstOrDefault(t => Norm(t) == Norm(f.SourceName)) ?? ImportFieldRow.Ignore;
        }
    }

    /// <summary>按位置匹配：第 N 个源字段对第 N 个目标字段。</summary>
    [RelayCommand]
    public void MatchByPosition()
    {
        for (var i = 0; i < Fields.Count; i++)
            Fields[i].Target = i + 1 < Fields[i].TargetChoices.Count ? Fields[i].TargetChoices[i + 1] : ImportFieldRow.Ignore;
    }

    [RelayCommand]
    public void IgnoreAll()
    {
        foreach (var f in Fields) f.Target = ImportFieldRow.Ignore;
    }

    // ================= ⑤ 导入模式 =================

    public IReadOnlyList<ImportMode> Modes { get; } = Enum.GetValues<ImportMode>();
    [ObservableProperty] private ImportMode _mode = ImportMode.Append;
    [ObservableProperty] private bool _continueOnError;
    [ObservableProperty] private int _commitEvery = 1000;

    // ================= ⑥ 开始 =================

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanBack), nameof(CanNext))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand))]
    private bool _isRunning;
    [ObservableProperty] private bool _finished;
    [ObservableProperty] private string _log = "";
    [ObservableProperty] private string _statsText = "";
    public ImportStats? LastStats { get; private set; }

    private bool CanStart() => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanStart))]
    public async Task StartAsync()
    {
        Step = 5;
        IsRunning = true;
        Finished = false;
        Log = "";
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var sw = Stopwatch.StartNew();
        var table = TargetTable;
        var mapped = Fields.Where(f => !f.IsIgnored).ToList();
        var (sheet, firstDataRow, lastDataRow, useExisting) = (Sheet, FirstDataRow, LastDataRow, UseExistingTable);
        var map = mapped.Select(f => new ImportColumnMap(f.SourceIndex, f.Target)).ToList();
        var options = new ImportOptions
        {
            Mode = Mode,
            KeyColumns = mapped.Where(f => f.IsKey).Select(f => f.Target).ToList(),
            ContinueOnError = ContinueOnError,
            CommitEvery = Math.Max(1, CommitEvery),
            EmptyAsNull = EmptyAsNull
        };
        Append($"[{DateTime.Now:HH:mm:ss}] 开始导入 {Path.GetFileName(FilePath)} → {table}（{Mode.DisplayName()}）");

        var messages = 0;
        void OnProgress(ImportStats stats, string? message)
        {
            var text = stats.ToString();
            Dispatcher.UIThread.Post(() =>
            {
                StatsText = text;
                if (message is not null && messages++ < 200) Append(message);
                else if (message is not null && messages == 201) Append("……错误太多，后面的不再逐条显示");
            });
        }

        var ok = false;
        try
        {
            LastStats = await Task.Run(async () =>
            {
                await using var conn = await ConnectionManager.OpenDedicatedAsync(_profile, Database, ct);
                var definition = _targetDefinition;
                if (!useExisting)
                {
                    var ddl = DataImporter.BuildCreateTable(_driver, Schema, table,
                        mapped.Select(f => (f.Target, string.IsNullOrWhiteSpace(f.Type) ? "varchar(255)" : f.Type.Trim())).ToList(), options.KeyColumns);
                    await using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = ddl;
                        await cmd.ExecuteNonQueryAsync(ct);
                    }
                    HistoryLog.Add(_profile, Schema ?? Database, ddl, TimeSpan.Zero);
                    OnProgress(new ImportStats(), $"已创建表 {table}");
                    definition = await _driver.DescribeTableAsync(conn, Database, Schema, table, ct);
                }
                using var source = OpenSource();
                return await DataImporter.ImportAsync(_driver, conn, Schema, table, definition!, DataRows(source, sheet, firstDataRow, lastDataRow), map, options, OnProgress, ct);
            }, ct);
            ok = true;
        }
        catch (OperationCanceledException)
        {
            Append($"[{DateTime.Now:HH:mm:ss}] 已停止，未提交的批次已回滚");
        }
        catch (ImportStoppedException ex)
        {
            Append($"[{DateTime.Now:HH:mm:ss}] 出错停止：{ex.Message}（未提交的批次已回滚，勾选「遇到错误继续」可跳过出错的行）");
        }
        catch (Exception ex)
        {
            Append($"[{DateTime.Now:HH:mm:ss}] 导入失败：{ex.GetBaseException().Message}");
            AppLog.Error("导入向导", ex);
        }
        finally
        {
            await Task.Yield();
            if (LastStats is not null) StatsText = LastStats.ToString();
            Append($"[{DateTime.Now:HH:mm:ss}] {(ok ? "导入完成" : "导入结束")}：{StatsText}，耗时 {sw.Elapsed.TotalSeconds:F1} 秒");
            HistoryLog.Add(_profile, Schema ?? Database, $"-- 导入 {FilePath} → {table}（{Mode.DisplayName()}）：{StatsText}", sw.Elapsed, ok ? null : "未完成");
            IsRunning = false;
            Finished = true;
            _cts?.Dispose();
            _cts = null;
            Completed?.Invoke(table);
        }
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Stop() => _cts?.Cancel();

    private void Append(string line) => Log = Log.Length == 0 ? line : Log + Environment.NewLine + line;
}
