using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Avalonia.Threading;
using Oarloom.Core.Abstractions;

namespace Oarloom.App.Services;

/// <summary>历史日志里的一条：程序代用户执行过的一条 SQL。</summary>
public sealed record HistoryEntry(DateTime Time, string Connection, string? Database, string Sql, TimeSpan Elapsed, string? Error)
{
    /// <summary>引擎名，日志头里显示（形如 [MySQL]）。</summary>
    public string Engine { get; init; } = "";

    /// <summary>
    /// 日志文件和历史日志窗口里的一段文本，格式：
    ///   [时间][引擎][连接名][库]
    ///   SQL;
    ///   Time: 0.076s
    /// </summary>
    public string ToText()
    {
        var head = $"[{Time:yyyy-MM-dd HH:mm:ss.fff}][{Engine}][{Connection}]" + (string.IsNullOrEmpty(Database) ? "" : $"[{Database}]");
        var sql = Sql.TrimEnd();
        var body = head + "\n" + sql + (sql.EndsWith(';') ? "" : ";") + $"\nTime: {Elapsed.TotalSeconds:F3}s";
        return Error is null ? body : body + "\n错误: " + Error.ReplaceLineEndings(" ");
    }

    public bool IsError => Error is not null;
}

/// <summary>
/// 历史日志（Ctrl+L）：记录查询编辑器、表数据页、表设计、运行 SQL 文件等执行过的全部 SQL。
/// 默认仅保留会话历史；显式启用后按天写到 %APPDATA%\Oarloom\history\yyyy-MM-dd.sql，内存里只留最近的若干条供窗口显示。
/// </summary>
public static class HistoryLog
{
    public static bool Persist => Environment.GetEnvironmentVariable("OARLOOM_SQL_HISTORY") == "1";
    private const int MemoryLimit = 2000;
    private static readonly object Sync = new();
    private static readonly LinkedList<HistoryEntry> Recent = new();

    public static string Directory => Path.Combine(
        AppPaths.Root, "history");

    /// <summary>新增记录时在界面线程上触发。</summary>
    public static event Action<HistoryEntry>? Added;

    public static void Add(ConnectionProfile profile, string? database, string sql, TimeSpan elapsed, string? error = null)
    {
        if (string.IsNullOrWhiteSpace(sql)) return;
        var entry = new HistoryEntry(DateTime.Now, profile.Name, database, sql, elapsed, error) { Engine = profile.Engine.DisplayName() };
        lock (Sync)
        {
            Recent.AddLast(entry);
            while (Recent.Count > MemoryLimit) Recent.RemoveFirst();
            if (Persist)
            {
                try
                {
                    System.IO.Directory.CreateDirectory(Directory);
                    File.AppendAllText(Path.Combine(Directory, $"{entry.Time:yyyy-MM-dd}.sql"), entry.ToText() + "\n", Encoding.UTF8);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 文件写入失败时仍可查看会话历史。
                }
            }
        }
        if (Added is { } handler)
        {
            if (Dispatcher.UIThread.CheckAccess()) handler(entry);
            else Dispatcher.UIThread.Post(() => handler(entry));
        }
    }

    public static IReadOnlyList<HistoryEntry> Snapshot()
    {
        lock (Sync) return new List<HistoryEntry>(Recent);
    }

    /// <summary>清空窗口里的记录（日志文件保留，免得误删）。</summary>
    public static void ClearMemory()
    {
        lock (Sync) Recent.Clear();
    }
}
