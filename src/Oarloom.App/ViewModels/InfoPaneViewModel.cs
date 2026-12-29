using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Oarloom.App.ViewModels;

public sealed record InfoItem(string Label, string Value);

/// <summary>信息窗格里对象所在位置的一级：连接 → 库 → 模式，带图标。</summary>
public sealed record InfoPathItem(string Text, string ImageKey, string? BadgeText = null, string? BadgeColor = null)
{
    public bool IsBadge => BadgeText is not null;
    public bool IsImage => BadgeText is null;
}

/// <summary>
/// 右侧信息窗格，含「常规 / DDL」两页。
/// DDL 只有切到 DDL 页时才去数据库取，单纯点选对象不产生额外查询。
/// </summary>
public partial class InfoPaneViewModel : ObservableObject
{
    private Func<Task<string>>? _ddlLoader;
    private bool _ddlLoaded;
    private int _version;

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _subtitle = "";
    [ObservableProperty] private string _iconKey = "IcoConnection";
    [ObservableProperty] private string _iconBrushKey = "IconClosedBrush";
    [ObservableProperty] private string _ddl = "";
    [ObservableProperty] private bool _hasObject;
    [ObservableProperty] private bool _hasDdl;
    [ObservableProperty] private int _selectedTabIndex;

    public ObservableCollection<InfoItem> Items { get; } = new();
    public ObservableCollection<InfoPathItem> Path { get; } = new();

    /// <summary>大图标：表 / 视图等用扁平图标，连接用引擎徽标。</summary>
    [ObservableProperty] private string _imageKey = "ImgObjects";
    [ObservableProperty] private string? _badgeText;
    [ObservableProperty] private string? _badgeColor;
    public bool IsBadge => BadgeText is not null;
    partial void OnBadgeTextChanged(string? value) => OnPropertyChanged(nameof(IsBadge));

    public bool IsGeneralPage => SelectedTabIndex == 0;
    public bool IsDdlPage => SelectedTabIndex == 1;

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsGeneralPage));
        OnPropertyChanged(nameof(IsDdlPage));
        if (value == 1) _ = LoadDdlAsync();
    }

    public void Clear()
    {
        _version++;
        HasObject = false;
        Title = "";
        Subtitle = "";
        Items.Clear();
        Path.Clear();
        Ddl = "";
        HasDdl = false;
        _ddlLoader = null;
    }

    public void Show(string title, string subtitle, string iconKey, string iconBrushKey,
        (string Label, string? Value)[] items, Func<Task<string>>? ddlLoader)
        => Show(title, subtitle, iconKey, iconBrushKey, items, ddlLoader, Array.Empty<InfoPathItem>(), "ImgObjects", null, null);

    public void Show(string title, string subtitle, string iconKey, string iconBrushKey,
        (string Label, string? Value)[] items, Func<Task<string>>? ddlLoader,
        IEnumerable<InfoPathItem> path, string imageKey, string? badgeText, string? badgeColor)
    {
        ImageKey = imageKey;
        BadgeText = badgeText;
        BadgeColor = badgeColor;
        Path.Clear();
        foreach (var p in path) Path.Add(p);
        _version++;
        HasObject = true;
        Title = title;
        Subtitle = subtitle;
        IconKey = iconKey;
        IconBrushKey = iconBrushKey;
        Items.Clear();
        foreach (var (label, value) in items)
            if (!string.IsNullOrEmpty(value)) Items.Add(new InfoItem(label, value));

        _ddlLoader = ddlLoader;
        _ddlLoaded = false;
        HasDdl = ddlLoader is not null;
        Ddl = "";
        if (!HasDdl) SelectedTabIndex = 0;
        else if (SelectedTabIndex == 1) _ = LoadDdlAsync();
    }

    private async Task LoadDdlAsync()
    {
        if (_ddlLoaded || _ddlLoader is null) return;
        _ddlLoaded = true;
        var version = _version;
        Ddl = "-- 正在载入…";
        try
        {
            var text = await _ddlLoader();
            if (version == _version) Ddl = string.IsNullOrWhiteSpace(text) ? "-- 无法获取定义（可能没有权限）" : text;
        }
        catch (Exception ex)
        {
            if (version == _version) Ddl = $"-- 载入失败：{ex.Message}";
        }
    }
}
