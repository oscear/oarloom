using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oarloom.App.Services;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Drivers;
using Oarloom.Core.Import;
using Oarloom.Core.Query;

namespace Oarloom.App.ViewModels;

/// <summary>
/// 运行 SQL 文件（右键连接 / 数据库 →「运行 SQL 文件」）。
/// 流式读文件、逐条执行，几百 MB 的转储文件也不会整份读进内存；识别 DELIMITER、$$、存储过程体。
/// 选项：编码、遇到错误继续、在一个事务里运行（出错或停止时整体回滚）。
/// </summary>
public partial class RunSqlFileViewModel : ObservableObject
{
    private readonly ConnectionProfile _profile;
    private readonly string? _database;
    private readonly string? _schema;
    private CancellationTokenSource? _cts;

    public RunSqlFileViewModel(ConnectionProfile profile, string? database, string? schema)
    {
        _profile = profile;
        _database = database;
        _schema = schema;
        Target = schema is null ? $"{profile.Name} / {database ?? "（默认库）"}" : $"{profile.Name} / {database} / {schema}";
    }

    public string Target { get; }
    public IReadOnlyList<string> Encodings => TextEncodings.Names;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    private string _filePath = "";
    [ObservableProperty] private string _encoding = TextEncodings.Auto;
    [ObservableProperty] private bool _continueOnError;
    [ObservableProperty] private bool _singleTransaction;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand))]
    private bool _isRunning;
    [ObservableProperty] private bool _finished;
    [ObservableProperty] private long _processed;
    [ObservableProperty] private long _errors;
    [ObservableProperty] private string _elapsedText = "0 秒";
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _log = "";
    [ObservableProperty] private bool _succeeded;

    /// <summary>由视图注入：选择 SQL 文件。</summary>
    public Func<Task<string?>>? PickFile { get; set; }

    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (PickFile is null) return;
        var path = await PickFile();
        if (!string.IsNullOrEmpty(path)) FilePath = path;
    }

    private bool CanStart() => !IsRunning && FilePath.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(CanStart))]
    public async Task StartAsync()
    {
        if (!File.Exists(FilePath)) { Append($"找不到文件：{FilePath}"); return; }
        IsRunning = true;
        Finished = false;
        Succeeded = false;
        Processed = Errors = 0;
        Progress = 0;
        Log = "";
        _cts = new CancellationTokenSource();
        var path = FilePath;
        var encodingName = Encoding;
        var continueOnError = ContinueOnError;
        var singleTx = SingleTransaction;
        var ct = _cts.Token;
        var sw = Stopwatch.StartNew();
        Append($"[{DateTime.Now:HH:mm:ss}] 开始运行 {path}");

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        long processed = 0, errors = 0, position = 0, length = 1;
        timer.Tick += (_, _) => Publish();
        timer.Start();

        void Publish()
        {
            Processed = Interlocked.Read(ref processed);
            Errors = Interlocked.Read(ref errors);
            Progress = Math.Min(100, Interlocked.Read(ref position) * 100.0 / Math.Max(1, Interlocked.Read(ref length)));
            ElapsedText = $"{sw.Elapsed.TotalSeconds:F1} 秒";
        }

        var pendingLog = new List<string>();
        void LogFromWorker(string line)
        {
            lock (pendingLog) pendingLog.Add(line);
            Dispatcher.UIThread.Post(() =>
            {
                List<string> lines;
                lock (pendingLog) { lines = new List<string>(pendingLog); pendingLog.Clear(); }
                foreach (var l in lines) Append(l);
            });
        }

        var ok = false;
        try
        {
            ok = await Task.Run(async () =>
            {
                var driver = DriverRegistry.Get(_profile.Engine);
                await using var conn = await ConnectionManager.OpenDedicatedAsync(_profile, _database, ct);
                if (_schema is not null && _profile.Engine == DbEngine.Dameng)
                {
                    await using var set = conn.CreateCommand();
                    set.CommandText = $"SET SCHEMA {driver.QuoteIdentifier(_schema)}";
                    await set.ExecuteNonQueryAsync(ct);
                }
                else if (_schema is not null && _profile.Engine is DbEngine.PostgreSql or DbEngine.Kingbase)
                {
                    await using var set = conn.CreateCommand();
                    set.CommandText = $"SET search_path TO {driver.QuoteIdentifier(_schema)}, public";
                    await set.ExecuteNonQueryAsync(ct);
                }

                using var reader = TextEncodings.OpenReader(path, encodingName);
                reader.Peek();
                LogFromWorker($"文件编码：{TextEncodings.DisplayName(reader.CurrentEncoding)}，大小 {reader.BaseStream.Length / 1024.0:N0} KB");
                Interlocked.Exchange(ref length, reader.BaseStream.Length);
                using var script = new SqlScriptReader(reader, SqlDialect.For(_profile.Engine));

                DbTransaction? tx = singleTx ? await conn.BeginTransactionAsync(ct) : null;
                var savepoints = tx is not null && continueOnError && driver.Engine is DbEngine.PostgreSql or DbEngine.Kingbase;
                try
                {
                    while (script.Next() is { } st)
                    {
                        ct.ThrowIfCancellationRequested();
                        var one = Stopwatch.StartNew();
                        try
                        {
                            if (savepoints) await tx!.SaveAsync("oarloom_stmt", ct);
                            await using var cmd = conn.CreateCommand();
                            cmd.Transaction = tx;
                            cmd.CommandText = st.Text;
                            cmd.CommandTimeout = 0;
                            await cmd.ExecuteNonQueryAsync(ct);
                            if (savepoints) await tx!.ReleaseAsync("oarloom_stmt", ct);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Interlocked.Increment(ref errors);
                            var preview = st.Text.Length > 200 ? st.Text[..200] + "…" : st.Text;
                            LogFromWorker($"[错误] 第 {st.Line} 行：{ex.GetBaseException().Message}\n    {preview.ReplaceLineEndings(" ")}");
                            HistoryLog.Add(_profile, _schema ?? _database, st.Text, one.Elapsed, ex.GetBaseException().Message);
                            if (!continueOnError) throw new ImportStoppedException($"第 {st.Line} 行出错，已停止", ex);
                            if (savepoints) await tx!.RollbackAsync("oarloom_stmt", ct);
                        }
                        Interlocked.Increment(ref processed);
                        // 进度按文件流已读到的字节位置估算（读取器有缓冲，略超前于实际执行位置）
                        Interlocked.Exchange(ref position, reader.BaseStream.Position);
                    }
                    if (tx is not null) await tx.CommitAsync(ct);
                    Interlocked.Exchange(ref position, Interlocked.Read(ref length));
                    return true;
                }
                catch
                {
                    if (tx is not null)
                    {
                        try { await tx.RollbackAsync(CancellationToken.None); LogFromWorker("事务已回滚，文件里的语句都没有生效"); }
                        catch { /* 连接已断 */ }
                    }
                    throw;
                }
                finally
                {
                    if (tx is not null) await tx.DisposeAsync();
                }
            }, ct);
        }
        catch (OperationCanceledException)
        {
            Append($"[{DateTime.Now:HH:mm:ss}] 已停止");
        }
        catch (ImportStoppedException ex)
        {
            Append($"[{DateTime.Now:HH:mm:ss}] {ex.Message}");
        }
        catch (Exception ex)
        {
            Append($"[{DateTime.Now:HH:mm:ss}] 运行失败：{ex.GetBaseException().Message}");
            AppLog.Error("运行 SQL 文件", ex);
        }
        finally
        {
            timer.Stop();
            await Task.Yield();
            Publish();
            if (ok) Progress = 100;
            Succeeded = ok && Errors == 0;
            Append($"[{DateTime.Now:HH:mm:ss}] {(ok ? "完成" : "结束")}：已处理 {Processed:N0} 条语句，错误 {Errors:N0} 条，耗时 {sw.Elapsed.TotalSeconds:F1} 秒");
            HistoryLog.Add(_profile, _schema ?? _database, $"-- 运行 SQL 文件 {path}：{Processed} 条语句，{Errors} 条错误", sw.Elapsed, ok ? null : "未完成");
            IsRunning = false;
            Finished = true;
            _cts?.Dispose();
            _cts = null;
            Completed?.Invoke();
        }
    }

    /// <summary>运行结束（成功或失败）后回调，MainViewModel 用它刷新对象树。</summary>
    public Action? Completed { get; set; }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Stop() => _cts?.Cancel();

    private void Append(string line) => Log = Log.Length == 0 ? line : Log + Environment.NewLine + line;
}
