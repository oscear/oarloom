using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Oarloom.App.Models;
using Oarloom.App.ViewModels;
using Oarloom.Core.Abstractions;

namespace Oarloom.App.Views;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _memoryTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly TreeView _tree;
    private readonly Grid _body;
    private GridLength _infoWidth = new(254);

    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
        _tree = this.FindControl<TreeView>("ObjectTree")!;
        _body = this.FindControl<Grid>("Body")!;

        // 状态栏内存读数常驻刷新，让「占用低」这件事随时可验证
        _memoryTimer.Tick += (_, _) => Vm?.RefreshMemoryInfo();
        _memoryTimer.Start();

        // 表节点没有子项，树控件不处理它的双击，事件会冒泡到这里；有子项的节点由树控件自己展开/收起
        _tree.DoubleTapped += OnTreeDoubleTapped;
        _tree.ContextRequested += OnTreeContextRequested;
        _tree.KeyDown += OnTreeKeyDown;

        DataContextChanged += (_, _) => WireUp();
        WireUp();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    /// <summary>最近一次弹出的右键菜单，供无头截图工具检查菜单内容。</summary>
    public ContextMenu? LastContextMenu { get; private set; }

    private void OpenMenu(ContextMenu menu, Control target)
    {
        LastContextMenu = menu;
        menu.Open(target);
    }

    private void WireUp()
    {
        if (Vm is not { } vm) return;
        vm.ConnectionDialogFactory = existing => new ConnectionDialog(existing).ShowDialog<ConnectionProfile?>(this);
        vm.Confirm = (title, msg) => Dialogs.ConfirmAsync(this, title, msg);
        vm.Alert = (title, msg) => Dialogs.AlertAsync(this, title, msg);
        vm.Prompt = (title, label, initial) => Dialogs.PromptAsync(this, title, label, initial);
        vm.CopyText = text => Clipboard?.SetTextAsync(text) ?? Task.CompletedTask;
        vm.ShowExportWizard = wizard => new ExportWizard(wizard).ShowDialog(this);
        vm.PickColumns = (title, available, selected, options) => ColumnPickerDialog.ShowAsync(this, title, available, selected, options);
        vm.PickSaveSqlFile = async name =>
        {
            var file = await StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
            {
                Title = "导出为 SQL",
                SuggestedFileName = name,
                DefaultExtension = "sql",
                FileTypeChoices = new[] { new Avalonia.Platform.Storage.FilePickerFileType("SQL 脚本文件") { Patterns = new[] { "*.sql" } } }
            });
            return file?.TryGetLocalPath();
        };
        vm.PickSaveFile = async (title, name, ext, typeName) =>
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = title,
                SuggestedFileName = name,
                DefaultExtension = ext,
                FileTypeChoices = new[] { new FilePickerFileType(typeName) { Patterns = new[] { "*." + ext } } }
            });
            return file?.TryGetLocalPath();
        };
        vm.PickOpenFile = async (title, patterns) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType(string.Join(", ", patterns)) { Patterns = patterns } }
            });
            return files.Count > 0 ? files[0].TryGetLocalPath() : null;
        };
        vm.ShowRunSqlFile = runner => new RunSqlFileWindow(runner).ShowDialog(this);
        vm.ShowImportWizard = wizard => new ImportWizard(wizard).ShowDialog(this);
        // Redis 键浏览页上的「命令行」按钮
        RedisKeysView.OpenConsole = tab =>
        {
            if (tab is null || Vm is null) return;
            var node = new Models.ObjectNode { Name = $"db{tab.Database}", Kind = DbObjectKind.Database, Profile = tab.Profile, Database = $"db{tab.Database}" };
            Vm.OpenRedisConsole(node);
        };
        vm.ExitAction = Close;
        vm.RefreshMemoryInfo();

        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.ShowInfoPane)) ApplyInfoPaneVisibility(vm.ShowInfoPane);
            if (e.PropertyName == nameof(MainViewModel.ShowNavPane)) ApplyNavPaneVisibility(vm.ShowNavPane);
        };
        ApplyInfoPaneVisibility(vm.ShowInfoPane);
    }

    /// <summary>信息窗格隐藏时把它那一列收成 0 宽，再显示时恢复用户拖过的宽度。</summary>
    private void ApplyInfoPaneVisibility(bool show)
    {
        var cols = _body.ColumnDefinitions;
        if (!show)
        {
            if (cols[4].Width.Value > 0) _infoWidth = cols[4].Width;
            cols[3].Width = new GridLength(0);
            cols[4].Width = new GridLength(0);
        }
        else
        {
            cols[3].Width = new GridLength(6);
            cols[4].Width = _infoWidth;
        }
    }

    private GridLength _navWidth = new(232);

    private void ApplyNavPaneVisibility(bool show)
    {
        var cols = _body.ColumnDefinitions;
        if (!show)
        {
            if (cols[0].Width.Value > 0) _navWidth = cols[0].Width;
            cols[0].Width = new GridLength(0);
            cols[1].Width = new GridLength(0);
        }
        else
        {
            cols[0].Width = _navWidth;
            cols[1].Width = new GridLength(6);
        }
    }

    // ================= 导航树 =================

    private static ObjectNode? NodeFrom(object? source) =>
        (source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true)?.DataContext as ObjectNode;

    private async void OnTreeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is null || NodeFrom(e.Source) is not { } node) return;
        await Vm.ActivateNodeAsync(node);
    }

    private void OnTreeContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is null) return;
        var item = (e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true);
        if (item?.DataContext is not ObjectNode node || node.IsPlaceholder) return;

        // 右键先选中，和 Windows 资源管理器一致
        Vm.SelectedNode = node;
        e.Handled = true;
        OpenMenu(BuildMenu(node), item);
    }

    private async void OnTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm?.SelectedNode is not { } node) return;
        e.Handled = await HandleObjectKey(node, e.Key);
    }

    // ================= 对象页表格 =================

    private static ObjectNode? RowNodeFrom(object? source) =>
        (source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext as ObjectNode;

    private async void OnObjectGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is null || RowNodeFrom(e.Source) is not { } node) return;
        await Vm.ActivateNodeAsync(node);
    }

    private void OnObjectGridContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is null || sender is not Control grid) return;
        e.Handled = true;
        if (RowNodeFrom(e.Source) is { } node)
        {
            Vm.Objects.Selected = node;
            OpenMenu(BuildMenu(node), grid);
        }
        else if (Vm.Objects.Container is { } container)
        {
            OpenMenu(BuildBlankAreaMenu(container), grid);
        }
    }

    private async void OnObjectGridKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm?.Objects.Selected is not { } node) return;
        e.Handled = await HandleObjectKey(node, e.Key);
    }

    /// <summary>树和对象页共用的快捷键：回车打开、Delete 删除、F2 重命名、F5 刷新。</summary>
    private async Task<bool> HandleObjectKey(ObjectNode node, Key key)
    {
        var vm = Vm!;
        switch (key)
        {
            case Key.Enter:
                await vm.ActivateNodeAsync(node);
                return true;
            case Key.Delete when node.IsTableLike:
                await vm.DropObjectAsync(node);
                return true;
            case Key.Delete when node.Kind == DbObjectKind.Query:
                await vm.DeleteSavedQueryAsync(node);
                return true;
            case Key.F2 when node.Kind == DbObjectKind.Query:
                await vm.RenameSavedQueryAsync(node);
                return true;
            case Key.Delete when node.Kind == DbObjectKind.Connection:
                await vm.DeleteConnectionAsync(node);
                return true;
            case Key.F2 when node.IsTableLike:
                await vm.RenameObjectAsync(node);
                return true;
            case Key.F5:
                await vm.RefreshNodeAsync(node);
                return true;
            default:
                return false;
        }
    }

    // ================= 右键菜单 =================

    /// <summary>按节点能力提供操作。破坏性操作单独分组。</summary>
    private ContextMenu BuildMenu(ObjectNode node)
    {
        var vm = Vm!;
        var items = new List<Control>();

        void Add(string header, ICommand? command, string? gesture = null, bool enabled = true) =>
            items.Add(new MenuItem
            {
                Header = header,
                Command = command,
                CommandParameter = node,
                InputGesture = gesture is null ? null : KeyGesture.Parse(gesture),
                IsEnabled = enabled && command is not null
            });
        void Dump() => items.Add(new MenuItem
        {
            Header = "导出为 SQL",
            ItemsSource = new List<Control>
            {
                new MenuItem { Header = "含记录…", Command = vm.DumpStructureAndDataCommand, CommandParameter = node },
                new MenuItem { Header = "仅定义…", Command = vm.DumpStructureCommand, CommandParameter = node }
            }
        });
        void Sep() => items.Add(new Separator());

        if (node.Kind == DbObjectKind.Connection)
        {
            if (node.IsConnected)
            {
                Add("刷新对象", vm.RefreshNodeCommand, "F5");
                Add("断开", vm.CloseConnectionCommand);
            }
            else Add("连接到此数据源", vm.OpenConnectionCommand);
            if (node.Profile?.Engine.IsKeyValue() != true)
            {
                Add("写 SQL", vm.NewQueryCommand, "Ctrl+Q");
                Add("从文件执行脚本…", vm.RunSqlFileCommand);
            }
            Sep();
            Add("修改连接参数…", vm.EditConnectionCommand);
            Add("创建连接副本", vm.DuplicateConnectionCommand);
            Add("复制名称", vm.CopyNameCommand);
            Add("添加数据源…", vm.NewConnectionCommand);
            Sep();
            Add("移除连接配置", vm.DeleteConnectionCommand, "Delete");
            return new ContextMenu { ItemsSource = items };
        }
        if (node.Profile?.Engine.IsKeyValue() == true)
        {
            Add("浏览键值", vm.ActivateNodeCommand, "Enter");
            Add("在终端中打开", vm.OpenRedisConsoleCommand);
            Add("复制名称", vm.CopyNameCommand);
            return new ContextMenu { ItemsSource = items };
        }

        switch (node.Kind)
        {
            case DbObjectKind.Database:
                Add("打开数据库", vm.OpenConnectionCommand, enabled: !node.IsConnected);
                Add("关闭数据库", vm.CloseDatabaseCommand, enabled: node.IsConnected);
                Sep();
                Add("新建查询", vm.NewQueryCommand, "Ctrl+Q");
                Add("运行 SQL 文件...", vm.RunSqlFileCommand);
                if (node.Container == node && node.IsConnected) Dump();
                if (node.Container == node) Add("在数据库中查找...", vm.FindInDatabaseCommand);
                Sep();
                Add("复制名称", vm.CopyNameCommand);
                Add("刷新", vm.RefreshNodeCommand, "F5", node.IsConnected);
                break;

            case DbObjectKind.Schema:
                Add("新建查询", vm.NewQueryCommand, "Ctrl+Q");
                Add("运行 SQL 文件...", vm.RunSqlFileCommand);
                Dump();
                Add("在数据库中查找...", vm.FindInDatabaseCommand);
                Sep();
                Add("复制名称", vm.CopyNameCommand);
                Add("刷新", vm.RefreshNodeCommand, "F5");
                break;

            case DbObjectKind.TableFolder:
                Add("新建表", vm.NewTableCommand);
                Add("导入向导...", vm.ImportWizardCommand);
                Add("导出向导...", vm.ExportObjectsCommand);
                Dump();
                Sep();
                Add("新建查询", vm.NewQueryCommand, "Ctrl+Q");
                Add("刷新", vm.RefreshNodeCommand, "F5");
                break;

            case DbObjectKind.ViewFolder:
                Add("新建查询", vm.NewQueryCommand, "Ctrl+Q");
                Add("刷新", vm.RefreshNodeCommand, "F5");
                break;

            case DbObjectKind.FunctionFolder:
                Add("刷新", vm.RefreshNodeCommand, "F5");
                break;

            case DbObjectKind.Table:
            case DbObjectKind.View:
                var isTable = node.Kind == DbObjectKind.Table;
                Add("浏览记录", vm.OpenTableCommand, "Enter");
                Add("写 SQL", vm.NewQueryCommand, "Ctrl+Q");
                if (isTable) Add("修改表结构", vm.DesignTableCommand);
                Add("刷新对象", vm.RefreshNodeCommand, "F5");
                Sep();
                Add("复制名称", vm.CopyNameCommand);
                Add("修改名称", vm.RenameObjectCommand, "F2");
                if (isTable)
                {
                    Add("创建空表", vm.NewTableCommand);
                    Add("复制结构", vm.CopyTableStructureCommand);
                    Add("复制结构和记录", vm.CopyTableWithDataCommand);
                    Add("从文件导入…", vm.ImportWizardCommand);
                    Dump();
                }
                Add("导出数据…", vm.ExportObjectsCommand);
                Sep();
                if (isTable)
                {
                    Add("清空记录 (DELETE)…", vm.EmptyTableCommand);
                    Add("截断表 (TRUNCATE)…", vm.TruncateTableCommand);
                }
                Add(isTable ? "删除表…" : "删除视图…", vm.DropObjectCommand, "Delete");
                break;

            case DbObjectKind.QueryFolder:
                Add("新建查询", vm.NewQueryCommand, "Ctrl+Q");
                Add("刷新", vm.RefreshNodeCommand, "F5");
                break;

            case DbObjectKind.Query:
                Add("打开查询", vm.ActivateNodeCommand, "Enter");
                Add("重命名", vm.RenameSavedQueryCommand, "F2");
                Add("删除查询", vm.DeleteSavedQueryCommand, "Delete");
                Sep();
                Add("新建查询", vm.NewQueryCommand, "Ctrl+Q");
                break;

            case DbObjectKind.Function or DbObjectKind.Procedure:
                Add("查看定义", vm.ActivateNodeCommand, "Enter");
                Sep();
                Add("复制名称", vm.CopyNameCommand);
                Add("刷新", vm.RefreshNodeCommand, "F5");
                break;
        }

        return new ContextMenu { ItemsSource = items };
    }

    /// <summary>对象页空白处右键。</summary>
    private ContextMenu BuildBlankAreaMenu(ObjectNode container)
    {
        var vm = Vm!;
        return new ContextMenu
        {
            ItemsSource = new List<Control>
            {
                new MenuItem { Header = vm.Objects.NewLabel, Command = vm.Objects.IsTables ? vm.NewTableCommand : null, CommandParameter = container, IsEnabled = vm.Objects.IsTables },
                new Separator(),
                new MenuItem { Header = "新建查询", Command = vm.NewQueryCommand, CommandParameter = container },
                new MenuItem { Header = "刷新", Command = vm.RefreshNodeCommand, CommandParameter = container, InputGesture = new KeyGesture(Key.F5) }
            }
        };
    }
}
