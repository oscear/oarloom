using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oarloom.App.Models;
using Oarloom.App.Services;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Redis;

namespace Oarloom.App.ViewModels.Tabs;

/// <summary>键列表里的一行。</summary>
public sealed class RedisKeyRow
{
    public required string Key { get; init; }
    public required string Type { get; init; }
    public TimeSpan? Ttl { get; init; }
    public long Length { get; init; }

    /// <summary>值预览，对应键列表里的「值」列。</summary>
    public string Preview { get; init; } = "";

    /// <summary>键占用的字节数（MEMORY USAGE），对应「大小」列。</summary>
    public long Bytes { get; init; } = -1;

    public string TtlText => Ttl is null ? "永不过期" : Ttl.Value.TotalSeconds < 1 ? "即将过期" :
        Ttl.Value.TotalDays >= 1 ? $"{Ttl.Value.TotalDays:F1} 天" :
        Ttl.Value.TotalHours >= 1 ? $"{Ttl.Value.TotalHours:F1} 小时" :
        Ttl.Value.TotalMinutes >= 1 ? $"{Ttl.Value.TotalMinutes:F0} 分钟" : $"{Ttl.Value.TotalSeconds:F0} 秒";

    public string LengthText => Length < 0 ? "" : Length.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>大小显示成 120 B / 1.2 KB。</summary>
    public string BytesText => Bytes < 0 ? "" :
        Bytes < 1024 ? $"{Bytes} B" :
        Bytes < 1024 * 1024 ? $"{Bytes / 1024.0:F1} KB" : $"{Bytes / 1024.0 / 1024.0:F1} MB";
}

/// <summary>值里的一行（哈希字段、列表元素、集合成员、有序集成员）。</summary>
public partial class RedisValueRow : ObservableObject
{
    [ObservableProperty] private string _field = "";
    [ObservableProperty] private string _value = "";
    [ObservableProperty] private string _score = "";

    /// <summary>原来的字段名 / 成员，改名时要用它定位。</summary>
    public string OriginalField { get; set; } = "";
    public string OriginalValue { get; set; } = "";
}

/// <summary>
/// Redis 键浏览页：上半是键列表（SCAN 分批，支持 user:* 这样的模式过滤），
/// 下半是选中键的值——字符串用文本框，哈希 / 列表 / 集合 / 有序集用网格，就地编辑后「应用」写回。
/// 布局和表数据页保持一致：工具栏、列表、底部状态行。
/// </summary>
public partial class RedisKeysTab : TabBase
{
    private const int PageSize = 500;
    private readonly ConnectionProfile _profile;
    private readonly int _db;
    private RedisDataSource? _redis;
    private CancellationTokenSource? _cts;
    private long _cursor;

    public RedisKeysTab(ObjectNode node)
    {
        _profile = node.Profile!;
        _db = int.TryParse(node.Database?.TrimStart('d', 'b'), out var i) ? i : 0;
        Title = $"db{_db} @{_profile.Name}";
        StatusText = "就绪";
    }

    public override string Key => $"redis|{_profile.Id}|{_db}";
    public override string IconKey => "IcoTable";
    public override string IconBrushKey => "IconTableBrush";
    public override string ImageKey => "ImgTable";

    public ConnectionProfile Profile => _profile;
    public int Database => _db;

    /// <summary>由 MainViewModel 注入。</summary>
    public Func<string, string, Task<bool>>? Confirm { get; set; }
    public Func<string, string, string, Task<string?>>? Prompt { get; set; }
    public Func<string, string, Task>? Alert { get; set; }

    public ObservableCollection<RedisKeyRow> Keys { get; } = new();
    public ObservableCollection<RedisValueRow> Values { get; } = new();

    [ObservableProperty] private string _pattern = "";
    [ObservableProperty] private bool _hasMore;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(IsStringValue), nameof(IsCollectionValue), nameof(ValueTitle))]
    private RedisKeyRow? _selectedKey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStringValue), nameof(IsCollectionValue))]
    private string _valueType = "";

    [ObservableProperty] private string _stringValue = "";
    [ObservableProperty] private string _valueInfo = "";
    [ObservableProperty] private bool _valueHasMore;
    [ObservableProperty] private string _errorMessage = "";

    public bool HasError => ErrorMessage.Length > 0;
    public bool HasSelection => SelectedKey is not null;
    public bool IsStringValue => ValueType == "string";
    public bool IsCollectionValue => ValueType is "hash" or "list" or "set" or "zset" or "stream";
    public bool IsHash => ValueType == "hash";
    public bool IsSorted => ValueType == "zset";

    /// <summary>「字段 / 下标」这一列只有哈希（字段名）和列表（下标）用得上，集合类的留空没意义。</summary>
    public bool HasFieldColumn => ValueType is "hash" or "list" or "stream";

    public string ValueTitle => SelectedKey is null ? "未选择键" : $"{SelectedKey.Key}（{SelectedKey.Type}）";

    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));

    partial void OnValueTypeChanged(string value)
    {
        OnPropertyChanged(nameof(IsHash));
        OnPropertyChanged(nameof(IsSorted));
        OnPropertyChanged(nameof(HasFieldColumn));
    }

    private void Report(string message, Exception? ex = null)
    {
        ErrorMessage = message;
        StatusText = message;
        AppLog.Error($"Redis db{_db}", ex?.ToString() ?? message);
    }

    private async Task<RedisDataSource> SourceAsync(CancellationToken ct = default) =>
        _redis ??= await RedisConnections.GetAsync(_profile, ct);

    // ================= 键列表 =================

    [RelayCommand]
    public async Task LoadAsync()
    {
        _cursor = 0;
        Keys.Clear();
        await ScanMoreAsync();
    }

    [RelayCommand]
    public async Task ScanMoreAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        _cts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();
        try
        {
            var redis = await SourceAsync(_cts.Token);
            // Redis 的 SCAN 每次只返回一小批，为了让列表不至于「点一次只多几条」，这里一次凑够一屏
            var loaded = 0;
            do
            {
                var (keys, cursor) = await redis.ScanAsync(_db, Pattern, _cursor, 200, withDetails: true, _cts.Token);
                foreach (var k in keys)
                {
                    Keys.Add(new RedisKeyRow { Key = k.Key, Type = k.Type, Ttl = k.Ttl, Length = k.Length, Preview = k.Preview, Bytes = k.Bytes });
                    loaded++;
                }
                _cursor = cursor;
            } while (_cursor != 0 && loaded < PageSize && !_cts.IsCancellationRequested);

            HasMore = _cursor != 0;
            ErrorMessage = "";
            var total = await redis.DatabaseSizeAsync(_db, _cts.Token);
            StatusText = $"已列出 {Keys.Count:N0} 个键" + (total >= 0 ? $"（库里共 {total:N0} 个）" : "") +
                         (HasMore ? "，还有更多" : "") + $"，耗时 {sw.Elapsed.TotalMilliseconds:F0} ms";
        }
        catch (OperationCanceledException)
        {
            StatusText = "已停止";
        }
        catch (Exception ex)
        {
            Report($"列出键失败：{ex.GetBaseException().Message}", ex);
        }
        finally
        {
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private Task ApplyPatternAsync() => LoadAsync();

    [RelayCommand]
    private void Stop() => _cts?.Cancel();

    partial void OnSelectedKeyChanged(RedisKeyRow? value) => _ = LoadValueAsync();

    // ================= 值 =================

    private long _valueOffset;

    public async Task LoadValueAsync()
    {
        Values.Clear();
        StringValue = "";
        ValueInfo = "";
        _valueOffset = 0;
        if (SelectedKey is null) { ValueType = ""; return; }
        await ReadValuePageAsync(reset: true);
    }

    [RelayCommand]
    public Task LoadMoreValuesAsync() => ReadValuePageAsync(reset: false);

    private async Task ReadValuePageAsync(bool reset)
    {
        if (SelectedKey is null) return;
        try
        {
            var redis = await SourceAsync();
            var page = await redis.ReadAsync(_db, SelectedKey.Key, reset ? 0 : _valueOffset, 500);
            ValueType = page.Type;
            if (page.Type == "string")
            {
                StringValue = page.Text ?? "";
                ValueInfo = $"字符串，{StringValue.Length:N0} 个字符";
                ValueHasMore = false;
                return;
            }
            foreach (var e in page.Entries)
                Values.Add(new RedisValueRow
                {
                    Field = e.Field, OriginalField = e.Field,
                    Value = e.Value, OriginalValue = e.Value,
                    Score = e.Score?.ToString(CultureInfo.InvariantCulture) ?? ""
                });
            _valueOffset = page.Cursor;
            ValueHasMore = page.Cursor != 0;
            ValueInfo = $"{page.Type}，共 {page.Total:N0} 项，已显示 {Values.Count:N0} 项";
            ErrorMessage = "";
        }
        catch (Exception ex)
        {
            Report($"读取值失败：{ex.GetBaseException().Message}", ex);
        }
    }

    /// <summary>字符串值：保存。</summary>
    [RelayCommand]
    private async Task SaveStringAsync()
    {
        if (SelectedKey is null || !IsStringValue) return;
        try
        {
            var redis = await SourceAsync();
            await redis.SetStringAsync(_db, SelectedKey.Key, StringValue);
            StatusText = $"已保存 {SelectedKey.Key}";
            HistoryLog.Add(_profile, $"db{_db}", $"SET {SelectedKey.Key} ...", TimeSpan.Zero);
        }
        catch (Exception ex) { Report($"保存失败：{ex.GetBaseException().Message}", ex); }
    }

    /// <summary>集合类值：把改过的行写回（哈希按字段、列表按下标、集合 / 有序集是删旧增新）。</summary>
    [RelayCommand]
    private async Task SaveValuesAsync()
    {
        if (SelectedKey is null || !IsCollectionValue) return;
        var key = SelectedKey.Key;
        try
        {
            var redis = await SourceAsync();
            var changed = 0;
            foreach (var row in Values)
            {
                switch (ValueType)
                {
                    case "hash":
                        if (row.Field != row.OriginalField || row.Value != row.OriginalValue)
                        {
                            if (row.Field != row.OriginalField && row.OriginalField.Length > 0)
                                await redis.HashDeleteAsync(_db, key, row.OriginalField);
                            await redis.HashSetAsync(_db, key, row.Field, row.Value);
                            changed++;
                        }
                        break;
                    case "list":
                        if (row.Value != row.OriginalValue && long.TryParse(row.Field, out var index))
                        {
                            await redis.ListSetAsync(_db, key, index, row.Value);
                            changed++;
                        }
                        break;
                    case "set":
                        if (row.Value != row.OriginalValue)
                        {
                            if (row.OriginalValue.Length > 0) await redis.SetRemoveAsync(_db, key, row.OriginalValue);
                            await redis.SetAddAsync(_db, key, row.Value);
                            changed++;
                        }
                        break;
                    case "zset":
                        var score = double.TryParse(row.Score, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 0;
                        if (row.Value != row.OriginalValue || row.Score.Length > 0)
                        {
                            if (row.Value != row.OriginalValue && row.OriginalValue.Length > 0)
                                await redis.SortedSetRemoveAsync(_db, key, row.OriginalValue);
                            await redis.SortedSetAddAsync(_db, key, row.Value, score);
                            changed++;
                        }
                        break;
                }
                row.OriginalField = row.Field;
                row.OriginalValue = row.Value;
            }
            StatusText = changed == 0 ? "没有改动" : $"已保存 {changed} 项改动";
            if (changed > 0) HistoryLog.Add(_profile, $"db{_db}", $"-- 修改键 {key} 的 {changed} 项", TimeSpan.Zero);
        }
        catch (Exception ex) { Report($"保存失败：{ex.GetBaseException().Message}", ex); }
    }

    /// <summary>集合类值：加一项。</summary>
    [RelayCommand]
    private async Task AddValueAsync()
    {
        if (SelectedKey is null || !IsCollectionValue || Prompt is null) return;
        var input = (await Prompt("添加", ValueType switch
        {
            "hash" => "字段名=值：",
            "zset" => "成员=分值：",
            _ => "值："
        }, ""))?.Trim();
        if (string.IsNullOrEmpty(input)) return;
        var key = SelectedKey.Key;
        try
        {
            var redis = await SourceAsync();
            var parts = input.Split('=', 2);
            switch (ValueType)
            {
                case "hash": await redis.HashSetAsync(_db, key, parts[0], parts.Length > 1 ? parts[1] : ""); break;
                case "list": await redis.ListPushAsync(_db, key, input); break;
                case "set": await redis.SetAddAsync(_db, key, input); break;
                case "zset":
                    var score = parts.Length > 1 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
                    await redis.SortedSetAddAsync(_db, key, parts[0], score);
                    break;
            }
            await LoadValueAsync();
        }
        catch (Exception ex) { Report($"添加失败：{ex.GetBaseException().Message}", ex); }
    }

    // ================= 键操作 =================

    [RelayCommand]
    private async Task NewKeyAsync()
    {
        if (Prompt is null) return;
        var name = (await Prompt("新建键", "键名：", ""))?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        var type = (await Prompt("新建键", "类型（string / list / set / zset / hash）：", "string"))?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(type)) return;
        try
        {
            var redis = await SourceAsync();
            await redis.CreateAsync(_db, name, type, "");
            HistoryLog.Add(_profile, $"db{_db}", $"-- 新建键 {name}（{type}）", TimeSpan.Zero);
            await LoadAsync();
            SelectedKey = Keys.FirstOrDefault(k => k.Key == name);
        }
        catch (Exception ex) { Report($"新建失败：{ex.GetBaseException().Message}", ex); }
    }

    [RelayCommand]
    public async Task DeleteKeyAsync()
    {
        if (SelectedKey is null) return;
        var key = SelectedKey.Key;
        if (Confirm is not null && !await Confirm("删除键", $"确定要删除键「{key}」吗？\n此操作不可撤销。")) return;
        try
        {
            var redis = await SourceAsync();
            await redis.DeleteAsync(_db, key);
            HistoryLog.Add(_profile, $"db{_db}", $"DEL {key}", TimeSpan.Zero);
            Keys.Remove(SelectedKey);
            SelectedKey = null;
            StatusText = $"已删除 {key}";
        }
        catch (Exception ex) { Report($"删除失败：{ex.GetBaseException().Message}", ex); }
    }

    [RelayCommand]
    private async Task RenameKeyAsync()
    {
        if (SelectedKey is null || Prompt is null) return;
        var old = SelectedKey.Key;
        var name = (await Prompt("重命名键", "新键名：", old))?.Trim();
        if (string.IsNullOrEmpty(name) || name == old) return;
        try
        {
            var redis = await SourceAsync();
            await redis.RenameAsync(_db, old, name);
            HistoryLog.Add(_profile, $"db{_db}", $"RENAME {old} {name}", TimeSpan.Zero);
            await LoadAsync();
            SelectedKey = Keys.FirstOrDefault(k => k.Key == name);
        }
        catch (Exception ex) { Report($"重命名失败：{ex.GetBaseException().Message}", ex); }
    }

    /// <summary>设置过期时间：输入秒数，留空表示永不过期。</summary>
    [RelayCommand]
    private async Task SetTtlAsync()
    {
        if (SelectedKey is null || Prompt is null) return;
        var key = SelectedKey.Key;
        var input = (await Prompt("设置过期时间", "多少秒后过期（留空 = 永不过期）：",
            SelectedKey.Ttl is { } t ? ((long)t.TotalSeconds).ToString(CultureInfo.InvariantCulture) : ""))?.Trim();
        if (input is null) return;
        try
        {
            var redis = await SourceAsync();
            TimeSpan? ttl = input.Length == 0 ? null : TimeSpan.FromSeconds(double.Parse(input, CultureInfo.InvariantCulture));
            await redis.ExpireAsync(_db, key, ttl);
            HistoryLog.Add(_profile, $"db{_db}", ttl is null ? $"PERSIST {key}" : $"EXPIRE {key} {input}", TimeSpan.Zero);
            var info = await redis.DescribeAsync(_db, key);
            var idx = Keys.IndexOf(SelectedKey);
            if (idx >= 0)
            {
                Keys[idx] = new RedisKeyRow { Key = info.Key, Type = info.Type, Ttl = info.Ttl, Length = info.Length, Preview = info.Preview, Bytes = info.Bytes };
                SelectedKey = Keys[idx];
            }
            StatusText = ttl is null ? $"{key} 已设为永不过期" : $"{key} 将在 {input} 秒后过期";
        }
        catch (Exception ex) { Report($"设置过期失败：{ex.GetBaseException().Message}", ex); }
    }

    public override ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        Keys.Clear();
        Values.Clear();
        return base.DisposeAsync();
    }
}
