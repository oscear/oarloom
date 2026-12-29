using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oarloom.App.Models;
using Oarloom.App.Services;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Drivers;
using Oarloom.Core.Query;

namespace Oarloom.App.ViewModels.Tabs;

/// <summary>
/// 在数据库中查找（工具 → 在数据库中查找）：在一个库 / 模式的全部表里找数据，或者在表名、字段名、注释里找结构。
/// 用独占连接逐表查，结果边查边出；双击结果打开这张表并带上匹配条件。
/// </summary>
public partial class FindInDatabaseTab : TabBase
{
    private readonly ConnectionProfile _profile;
    private readonly IDbDriver _driver;
    private CancellationTokenSource? _cts;

    public FindInDatabaseTab(ObjectNode container)
    {
        Container = container;
        _profile = container.Profile!;
        _driver = DriverRegistry.Get(_profile.Engine);
        Title = $"在数据库中查找 - {container.Name}";
        StatusText = "输入要查找的内容后点「查找」";
    }

    public ObjectNode Container { get; }
    public string Scope => Container.Schema is null ? $"{_profile.Name} / {Container.Database}" : $"{_profile.Name} / {Container.Database} / {Container.Schema}";

    public override string Key => $"find|{_profile.Id}|{Container.Database}|{Container.Schema}";
    public override string IconKey => "IcoSearch";
    public override string IconBrushKey => "IconQueryBrush";

    public IReadOnlyList<string> MatchModes { get; } = ["包含", "完全匹配", "开头是"];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand))]
    private string _text = "";
    [ObservableProperty] private string _matchMode = "包含";
    [ObservableProperty] private bool _caseSensitive;
    [ObservableProperty] private bool _searchData = true;

    public ObservableCollection<SearchHit> Results { get; } = new();
    [ObservableProperty] private SearchHit? _selectedResult;

    /// <summary>双击结果：由 MainViewModel 注入，打开表（数据结果带条件）。</summary>
    public Func<FindInDatabaseTab, SearchHit, Task>? OpenHit { get; set; }

    private bool CanSearch() => !IsBusy && Text.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(CanSearch))]
    public async Task SearchAsync()
    {
        Results.Clear();
        IsBusy = true;
        SearchCommand.NotifyCanExecuteChanged();
        _cts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();
        var options = new DatabaseSearchOptions
        {
            Text = Text.Trim(),
            CaseSensitive = CaseSensitive,
            SearchData = SearchData,
            Match = MatchMode switch { "完全匹配" => SearchMatch.Exact, "开头是" => SearchMatch.StartsWith, _ => SearchMatch.Contains }
        };
        var database = Container.Database ?? "";
        var schema = Container.Schema;
        int done = 0, failed = 0;
        try
        {
            await using var conn = await ConnectionManager.OpenDedicatedAsync(_profile, database, _cts.Token);
            var tables = await _driver.ListTablesAsync(conn, database, schema, _cts.Token);
            if (options.SearchData)
            {
                // 视图可能很慢且和表重复，数据查找只查表
                foreach (var t in tables.Where(t => !t.Kind.Contains("VIEW", StringComparison.OrdinalIgnoreCase)))
                {
                    _cts.Token.ThrowIfCancellationRequested();
                    StatusText = $"正在查找 {t.Name}（{done + 1}/{tables.Count}）…";
                    try
                    {
                        var hit = await DatabaseSearcher.SearchTableAsync(_driver, conn, database, schema, t, options, _cts.Token);
                        if (hit is not null) Results.Add(hit);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failed++;
                        Results.Add(new SearchHit(schema, t.Name, "错误", ex.GetBaseException().Message, 0, null));
                        if (conn.State != System.Data.ConnectionState.Open) throw;
                    }
                    done++;
                }
            }
            else
            {
                var hits = await DatabaseSearcher.SearchStructureAsync(_driver, conn, database, schema, tables, options,
                    name => { StatusText = $"正在查找 {name}…"; done++; return true; }, _cts.Token);
                foreach (var h in hits) Results.Add(h);
            }
            StatusText = $"查找完成：{Results.Count(r => r.Kind != "错误")} 项匹配，查了 {done} 张表" + (failed > 0 ? $"，{failed} 张表出错" : "") + $"，耗时 {sw.Elapsed.TotalSeconds:F1} 秒";
        }
        catch (OperationCanceledException)
        {
            StatusText = $"已停止：已查 {done} 张表，找到 {Results.Count} 项";
        }
        catch (Exception ex)
        {
            StatusText = $"查找失败：{ex.GetBaseException().Message}";
            AppLog.Error("在数据库中查找", ex);
        }
        finally
        {
            IsBusy = false;
            SearchCommand.NotifyCanExecuteChanged();
            _cts.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    public void Stop() => _cts?.Cancel();

    [RelayCommand]
    private async Task OpenAsync(SearchHit? hit)
    {
        hit ??= SelectedResult;
        if (hit is null || hit.Kind is "错误" or "函数" or "过程" || OpenHit is null) return;
        await OpenHit(this, hit);
    }

    public override ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        return base.DisposeAsync();
    }
}
