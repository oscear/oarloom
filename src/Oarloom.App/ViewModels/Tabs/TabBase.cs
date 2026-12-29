using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Oarloom.App.ViewModels.Tabs;

/// <summary>工作区标签页基类。「对象」页、表数据窗口、查询窗口在这里都是一个标签。</summary>
public abstract partial class TabBase : ObservableObject, IAsyncDisposable
{
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _isBusy;

    /// <summary>「对象」页常驻不可关，其余页签标题右侧带关闭叉。</summary>
    public virtual bool CanClose => true;

    /// <summary>去重键：同一张表的数据页只开一个，再次双击切过去。</summary>
    public virtual string Key => Title;

    /// <summary>标签左侧的小图标资源名。</summary>
    public abstract string IconKey { get; }
    public abstract string IconBrushKey { get; }

    /// <summary>页签标题前的扁平图标（FlatIcons.axaml）。</summary>
    public virtual string ImageKey => IconKey switch
    {
        "IcoView" => "ImgView",
        "IcoQuery" => "ImgQuery",
        "IcoFunction" => "ImgFunction",
        _ => "ImgTable"
    };

    /// <summary>由 MainViewModel 注入，点标签上的叉时调用。</summary>
    public Action<TabBase>? CloseRequested { get; set; }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke(this);

    /// <summary>关页签时释放独占连接等资源。</summary>
    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
