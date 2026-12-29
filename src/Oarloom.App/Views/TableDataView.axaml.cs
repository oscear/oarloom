using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using Oarloom.App.Controls;
using Oarloom.App.ViewModels.Tabs;
using Oarloom.Core.Query;

namespace Oarloom.App.Views;

/// <summary>
/// 表数据页视图。编辑状态的呈现（行首标记、底色）、单元格区域选择、复制粘贴、查找栏、右键菜单、快捷键都在这里，
/// 真正的增删改逻辑在 TableDataTab。
/// </summary>
public partial class TableDataView : UserControl
{
    private readonly DataGrid _grid;
    private readonly CellRangeSelector _range;
    private readonly TextBox _findBox;

    public TableDataView()
    {
        AvaloniaXamlLoader.Load(this);
        _grid = this.FindControl<DataGrid>("Grid")!;
        _findBox = this.FindControl<TextBox>("FindBox")!;
        _range = new CellRangeSelector(_grid);

        _grid.LoadingRow += (_, e) =>
        {
            AttachRow(e.Row);
            Avalonia.Threading.Dispatcher.UIThread.Post(() => PaintFind(e.Row), Avalonia.Threading.DispatcherPriority.Background);
        };
        _grid.UnloadingRow += (_, e) => DetachRow(e.Row);
        _grid.ContextRequested += OnGridContextRequested;
        _grid.AddHandler(PointerPressedEvent, OnGridPointerPressed, RoutingStrategies.Tunnel);
        _grid.AddHandler(KeyDownEvent, OnGridKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnViewKeyDown, RoutingStrategies.Tunnel);

        // 当前单元格变化时通知文本编辑面板
        _grid.CurrentCellChanged += (_, _) => SyncCurrentCell();

        // 点列头：交给数据库重新排序（升序 → 降序 → 取消），不让网格只在当前页里排
        _grid.Sorting += async (_, e) =>
        {
            e.Handled = true;
            var index = _grid.Columns.IndexOf(e.Column);
            if (Tab is { } tab && index >= 0 && index < tab.Columns.Count)
                await tab.ToggleSortByColumnAsync(tab.Columns[index].Name);
        };

        // 筛选/排序面板里按回车直接应用
        this.FindControl<Border>("FilterPanel")!.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || Tab is not { } tab) return;
            e.Handled = true;
            tab.ApplyFilterCommand.Execute(null);
        }, RoutingStrategies.Tunnel);

        this.FindControl<Button>("AddButton")!.Click += (_, _) => AddRecord();
        this.FindControl<Button>("DeleteButton")!.Click += (_, _) => DeleteSelected();
        this.FindControl<ToggleButton>("GridViewButton")!.Click += (_, _) => { if (Tab is { } t) t.IsFormView = false; };
        this.FindControl<ToggleButton>("FormViewButton")!.Click += (_, _) => { if (Tab is { } t) t.IsFormView = true; };
        // 先执行再关浮层：浮层关闭后里面控件的 DataContext 会断开，命令绑定就失效了
        this.FindControl<Button>("PageSettingsApply")!.Click += (_, _) =>
        {
            if (Tab is not { } tab) return;
            tab.ApplyPageSettingsCommand.Execute(null);
            tab.ShowLimitEditor = false;
        };

        // 查找栏
        this.FindControl<Button>("FindNextButton")!.Click += (_, _) => FindNext(false);
        this.FindControl<Button>("FindPrevButton")!.Click += (_, _) => FindNext(true);
        this.FindControl<Button>("FindCloseButton")!.Click += (_, _) => CloseFind();
        this.FindControl<Button>("ReplaceButton")!.Click += (_, _) => ReplaceCurrent();
        this.FindControl<Button>("ReplaceAllButton")!.Click += (_, _) => Tab?.ReplaceAll();
        _findBox.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            FindNext(e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        }, RoutingStrategies.Tunnel);

        // 查找内容、开关变了就重画黄色高亮
        TableDataTab? watched = null;
        void OnTabChanged(object? _, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(TableDataTab.FindText) or nameof(TableDataTab.HighlightAll)
                or nameof(TableDataTab.ShowFind) or nameof(TableDataTab.FindMatchCase))
                Avalonia.Threading.Dispatcher.UIThread.Post(PaintFindAll, Avalonia.Threading.DispatcherPriority.Background);
        }
        DataContextChanged += (_, _) =>
        {
            if (watched is not null)
            {
                watched.PropertyChanged -= OnTabChanged;
                watched.ColumnVisibilityChanged -= ApplyColumnVisibility;
            }
            watched = Tab;
            if (watched is not null)
            {
                watched.PropertyChanged += OnTabChanged;
                watched.ColumnVisibilityChanged += ApplyColumnVisibility;
            }
            Avalonia.Threading.Dispatcher.UIThread.Post(PaintFindAll, Avalonia.Threading.DispatcherPriority.Background);
            Avalonia.Threading.Dispatcher.UIThread.Post(ApplyColumnVisibility, Avalonia.Threading.DispatcherPriority.Background);
        };
    }

    private TableDataTab? Tab => DataContext as TableDataTab;

    /// <summary>把「列」下拉里的勾选状态落到网格上：去掉勾的列直接隐藏，复制、导出也会跟着只取可见列。</summary>
    private void ApplyColumnVisibility()
    {
        if (Tab is not { } tab) return;
        // 列刚重建时网格可能还没跟上，等下一轮再刷
        if (_grid.Columns.Count != tab.ColumnToggles.Count)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(ApplyColumnVisibility, Avalonia.Threading.DispatcherPriority.Background);
            return;
        }
        for (var i = 0; i < _grid.Columns.Count; i++) _grid.Columns[i].IsVisible = tab.ColumnToggles[i].Visible;
    }

    /// <summary>「全部高亮」：把命中查找内容的单元格涂成淡黄（Highlight All）。</summary>
    private void PaintFind(DataGridRow row)
    {
        if (Tab is not { } tab || row.DataContext is not GridRow data) return;
        var on = tab.ShowFind && tab.HighlightAll && tab.FindText.Length > 0;
        for (var c = 0; c < _grid.Columns.Count && c < tab.Columns.Count; c++)
            if (_grid.Columns[c].GetCellContent(row)?.FindAncestorOfType<DataGridCell>() is { } cell)
                cell.Classes.Set("found", on && tab.CellMatches(data, c));
    }

    public void PaintFindAll()
    {
        foreach (var row in _grid.GetVisualDescendants().OfType<DataGridRow>()) PaintFind(row);
    }
    /// <summary>最近一次弹出的右键菜单，供无头截图工具检查。</summary>
    public ContextMenu? LastContextMenu { get; private set; }
    /// <summary>单元格区域选择，供无头测试检查。</summary>
    public CellRangeSelector Range => _range;

    // ================= 行状态呈现 =================

    private void AttachRow(DataGridRow row)
    {
        if (row.DataContext is GridRow data)
        {
            data.PropertyChanged -= OnRowStateChanged;
            data.PropertyChanged += OnRowStateChanged;
        }
        ApplyRowState(row);
    }

    private void DetachRow(DataGridRow row)
    {
        if (row.DataContext is GridRow data) data.PropertyChanged -= OnRowStateChanged;
    }

    private void OnRowStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(GridRow.State)) return;
        foreach (var row in _grid.GetVisualDescendants().OfType<DataGridRow>())
            if (row.DataContext == sender) ApplyRowState(row);
    }

    /// <summary>行首标记和底色：改过的行、新行、待删除的行一眼能看出来。</summary>
    private static void ApplyRowState(DataGridRow row)
    {
        var state = (row.DataContext as GridRow)?.State ?? RowState.Unchanged;
        row.Classes.Set("modified", state == RowState.Modified);
        row.Classes.Set("new", state == RowState.New);
        row.Classes.Set("deleted", state == RowState.Deleted);
        row.Header = state switch
        {
            RowState.Modified => "✎",
            RowState.New => "＋",
            RowState.Deleted => "✕",
            _ => null
        };
    }

    private void SyncCurrentCell()
    {
        if (Tab is not { } tab) return;
        var row = _grid.SelectedItem is GridRow r ? tab.Rows.IndexOf(r) : -1;
        tab.SetCurrentCell(row, CurrentColumnIndex);
    }

    // ================= 动作 =================

    private void AddRecord()
    {
        if (Tab?.AddRecord() is not { } row || _grid.Columns.Count == 0) return;
        _grid.SelectedItem = row;
        _grid.ScrollIntoView(row, _grid.Columns[0]);
        _grid.CurrentColumn = _grid.Columns[0];
        _grid.Focus();
        _grid.BeginEdit();
    }

    private void DeleteSelected()
    {
        if (Tab is not { IsEditable: true } tab) return;
        _grid.CommitEdit();
        tab.DeleteRecords(_grid.SelectedItems.OfType<GridRow>());
    }

    private void SortCurrent(TableDataTab tab, bool? descending)
    {
        if (CurrentColumnIndex >= 0 && CurrentColumnIndex < tab.Columns.Count)
            _ = tab.SortByColumnAsync(tab.Columns[CurrentColumnIndex].Name, descending);
    }

    private int CurrentColumnIndex => _grid.CurrentColumn is { } c ? _grid.Columns.IndexOf(c) : -1;

    /// <summary>按网格顺序排好的选中行。</summary>
    private List<GridRow> SelectedRows(TableDataTab tab) =>
        _grid.SelectedItems.OfType<GridRow>().OrderBy(r => tab.Rows.IndexOf(r)).ToList();

    private void SetCurrentCells(string? value)
    {
        if (Tab is not { } tab || CurrentColumnIndex < 0) return;
        _grid.CommitEdit();
        if (_range.IsMulti)
        {
            foreach (var row in _range.RangeRows)
                foreach (var c in _range.Columns) tab.SetCell(row, c, value);
            return;
        }
        foreach (var row in SelectedRows(tab)) tab.SetCell(row, CurrentColumnIndex, value);
    }

    /// <summary>复制为语句 / 文本的范围：选了多格按区域；否则是选中的整行。</summary>
    private (List<GridRow> Rows, List<int> Cols) CopyScope(TableDataTab tab)
    {
        if (_range.IsMulti) return (_range.RangeRows.ToList(), _range.Columns.ToList());
        var cols = Enumerable.Range(0, _grid.Columns.Count).Where(i => _grid.Columns[i].IsVisible && i < tab.Columns.Count).ToList();
        return (SelectedRows(tab), cols);
    }

    private async Task SetClipboardAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(text);
        LastClipboardText = text;
    }

    /// <summary>最近一次写进剪贴板的文本，供无头测试检查（无头平台没有真实剪贴板）。</summary>
    public string? LastClipboardText { get; private set; }

    /// <summary>Ctrl+C：多格按制表符分隔复制，单格复制它的值。</summary>
    public async Task CopyAsync()
    {
        if (Tab is not { } tab) return;
        _grid.CommitEdit();
        if (_range.IsMulti)
        {
            await SetClipboardAsync(GridCopy.TabSeparated(tab.Columns, _range.RangeRows, _range.Columns, header: false, data: true));
            return;
        }
        if (_grid.SelectedItem is not GridRow row || CurrentColumnIndex < 0) return;
        await SetClipboardAsync(row.IsNull(CurrentColumnIndex) ? "" : row[CurrentColumnIndex]);
    }

    public async Task CopyAsAsync(string kind)
    {
        if (Tab is not { } tab) return;
        _grid.CommitEdit();
        var (rows, cols) = CopyScope(tab);
        if (rows.Count == 0 || cols.Count == 0) return;
        var text = kind switch
        {
            "insert" => GridCopy.Insert(tab.Driver, tab.Schema, tab.TableName, tab.Columns, rows, cols),
            "update" => GridCopy.Update(tab.Driver, tab.Schema, tab.TableName, tab.Columns, tab.Definition, rows, cols),
            "names" => GridCopy.TabSeparated(tab.Columns, rows, cols, header: true, data: false),
            "namesdata" => GridCopy.TabSeparated(tab.Columns, rows, cols, header: true, data: true),
            _ => GridCopy.TabSeparated(tab.Columns, rows, cols, header: false, data: true)
        };
        await SetClipboardAsync(text);
        tab.StatusText = kind switch
        {
            "insert" => $"已复制 {rows.Count} 条 INSERT 语句",
            "update" => $"已复制 {rows.Count(r => r.State != RowState.New)} 条 UPDATE 语句",
            _ => "已复制"
        };
    }

    /// <summary>
    /// Ctrl+V：把制表符分隔的文本从当前格（或选区左上角）开始逐格写入，超出现有行时追加新记录。
    /// 剪贴板只有一个值而选中了多格时，用它填满整个选区。写入的是待应用的修改。
    /// </summary>
    public async Task PasteAsync(string? textOverride = null)
    {
        if (Tab is not { IsEditable: true } tab) return;
        var text = textOverride;
        if (text is null && TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
            text = await cb.TryGetTextAsync();
        if (string.IsNullOrEmpty(text)) return;
        _grid.CommitEdit();

        var data = StatementGenerator.ParseTabSeparated(text);
        if (data.Count == 0) return;

        if (data.Count == 1 && data[0].Count == 1 && _range.IsMulti)
        {
            foreach (var row in _range.RangeRows)
                foreach (var c in _range.Columns) tab.SetCell(row, c, data[0][0]);
            tab.StatusText = "已粘贴（未应用）";
            return;
        }

        var startRow = _range.HasRange ? _range.Top : _grid.SelectedItem is GridRow sel ? tab.Rows.IndexOf(sel) : 0;
        var startCol = _range.HasRange ? _range.Left : System.Math.Max(0, CurrentColumnIndex);
        if (startRow < 0) startRow = 0;

        var visibleCols = Enumerable.Range(0, tab.Columns.Count).Where(i => _grid.Columns[i].IsVisible && i >= startCol).ToList();
        var written = 0;
        for (var r = 0; r < data.Count; r++)
        {
            var index = startRow + r;
            GridRow row;
            if (index < tab.Rows.Count) row = tab.Rows[index];
            else if (tab.AddRecord() is { } added) row = added;
            else break;
            if (row.State == RowState.Deleted) continue;
            for (var c = 0; c < data[r].Count && c < visibleCols.Count; c++)
            {
                tab.SetCell(row, visibleCols[c], data[r][c]);
                written++;
            }
        }
        _range.Set(startRow, startCol, startRow + data.Count - 1, visibleCols.Count == 0 ? startCol : visibleCols[System.Math.Min(visibleCols.Count, data.Max(d => d.Count)) - 1]);
        tab.StatusText = $"已粘贴 {written} 个单元格（未应用）";
    }

    // ================= 查找 / 替换 =================

    public void OpenFind(bool replace = false)
    {
        if (Tab is not { } tab) return;
        tab.ShowFind = true;
        if (replace && tab.IsEditable) tab.ShowReplace = true;
        // 选中单格时把它的值带进查找框
        if (tab.FindText.Length == 0 && _grid.SelectedItem is GridRow row && CurrentColumnIndex >= 0 && !row.IsNull(CurrentColumnIndex))
            tab.FindText = row[CurrentColumnIndex];
        _findBox.Focus();
        _findBox.SelectAll();
    }

    private void CloseFind()
    {
        if (Tab is { } tab) tab.ShowFind = false;
        _grid.Focus();
    }

    public void FindNext(bool backward)
    {
        if (Tab is not { } tab) return;
        _grid.CommitEdit();
        var row = _grid.SelectedItem is GridRow r ? tab.Rows.IndexOf(r) : -1;
        var visible = Enumerable.Range(0, tab.Columns.Count).Where(i => _grid.Columns[i].IsVisible).ToList();
        if (tab.FindNext(row, CurrentColumnIndex, backward, visible) is not { } hit) return;
        GoToCell(tab, hit.Row, hit.Col);
    }

    private void GoToCell(TableDataTab tab, int row, int col)
    {
        var item = tab.Rows[row];
        _grid.SelectedItem = item;
        _grid.CurrentColumn = _grid.Columns[col];
        _grid.ScrollIntoView(item, _grid.Columns[col]);
        _range.Set(row, col, row, col);
        tab.SetCurrentCell(row, col);
    }

    private void ReplaceCurrent()
    {
        if (Tab is not { } tab) return;
        var row = _grid.SelectedItem is GridRow r ? tab.Rows.IndexOf(r) : -1;
        if (!tab.ReplaceAt(row, CurrentColumnIndex)) { FindNext(false); return; }
        FindNext(false);
    }

    // ================= 鼠标 / 键盘 =================

    /// <summary>右键先把点到的单元格设为当前格，这样「设置为 NULL」作用在点到的那一格上；点在已选区域里则保留区域。</summary>
    private void OnGridPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_grid).Properties.IsRightButtonPressed) return;
        var cell = (e.Source as Avalonia.Visual)?.FindAncestorOfType<DataGridCell>(includeSelf: true);
        var row = cell?.FindAncestorOfType<DataGridRow>();
        if (cell is null || row?.DataContext is not GridRow data) return;

        var column = _grid.Columns.FirstOrDefault(c => c.GetCellContent(row)?.FindAncestorOfType<DataGridCell>() == cell);
        if (!_grid.SelectedItems.Contains(data)) _grid.SelectedItem = data;
        if (column is not null) _grid.CurrentColumn = column;
    }

    /// <summary>列头右键菜单：排序、筛选、隐藏 / 显示列、复制字段名。</summary>
    private bool TryOpenHeaderMenu(TableDataTab tab, ContextRequestedEventArgs e)
    {
        var header = (e.Source as Avalonia.Visual)?.FindAncestorOfType<DataGridColumnHeader>(includeSelf: true);
        if (header is null) return false;
        e.Handled = true;
        // 列头在可视树里的次序不等于列顺序，按横坐标排序后对应列序号（本网格禁止拖动列）
        var headers = _grid.GetVisualDescendants().OfType<DataGridColumnHeader>()
            .Where(h => h.IsVisible && h.Bounds.Width > 0 && h.GetVisualParent() is Avalonia.Controls.Primitives.DataGridColumnHeadersPresenter)
            .OrderBy(h => h.Bounds.X).ToList();
        var visibleColumns = _grid.Columns.Where(c => c.IsVisible).ToList();
        var position = headers.IndexOf(header);
        if (position < 0 || position >= visibleColumns.Count) return true;
        var column = visibleColumns[position];
        var index = _grid.Columns.IndexOf(column);
        if (index < 0 || index >= tab.Columns.Count) return true;
        var name = tab.Columns[index].Name;

        MenuItem Item(string text, System.Action action, bool enabled = true)
        {
            var mi = new MenuItem { Header = text, IsEnabled = enabled };
            mi.Click += (_, _) => action();
            return mi;
        }

        LastContextMenu = new ContextMenu
        {
            ItemsSource = new List<Control>
            {
                Item("升序排序", () => _ = tab.SortByColumnAsync(name, false)),
                Item("降序排序", () => _ = tab.SortByColumnAsync(name, true)),
                Item("移除排序", () => _ = tab.SortByColumnAsync(name, null), tab.ActiveOrder.Length > 0),
                new Separator(),
                Item("筛选...", () => tab.AddFilterForColumn(name)),
                new Separator(),
                Item("选择此列", () => { if (tab.Rows.Count > 0) _range.Set(0, index, tab.Rows.Count - 1, index); }),
                Item("隐藏列", () => column.IsVisible = false, visibleColumns.Count > 1),
                Item("显示全部列", () => { foreach (var c in _grid.Columns) c.IsVisible = true; }, visibleColumns.Count < _grid.Columns.Count),
                new Separator(),
                Item("复制字段名", async () => await SetClipboardAsync(name))
            }
        };
        LastContextMenu.Open(header);
        return true;
    }

    private void OnGridContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Tab is not { } tab) return;
        if (TryOpenHeaderMenu(tab, e)) return;
        e.Handled = true;
        var editable = tab.IsEditable;
        var hasRow = _grid.SelectedItem is GridRow;

        MenuItem Item(string header, System.Action action, bool enabled = true, string? gesture = null)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled, InputGesture = gesture is null ? null : KeyGesture.Parse(gesture) };
            mi.Click += (_, _) => action();
            return mi;
        }

        var menu = new ContextMenu
        {
            ItemsSource = new List<Control>
            {
                Item("设置为 NULL", () => SetCurrentCells(null), editable && hasRow),
                Item("设置为空白字符串", () => SetCurrentCells(""), editable && hasRow),
                new Separator(),
                new MenuItem
                {
                    Header = "筛选",
                    IsEnabled = hasRow && CurrentColumnIndex >= 0,
                    ItemsSource = new List<Control>
                    {
                        Item("等于此值", () => _ = tab.QuickFilterAsync(CurrentColumnIndex, FilterOperator.Equal)),
                        Item("不等于此值", () => _ = tab.QuickFilterAsync(CurrentColumnIndex, FilterOperator.NotEqual)),
                        Item("包含此值", () => _ = tab.QuickFilterAsync(CurrentColumnIndex, FilterOperator.Contains)),
                        Item("大于此值", () => _ = tab.QuickFilterAsync(CurrentColumnIndex, FilterOperator.Greater)),
                        Item("小于此值", () => _ = tab.QuickFilterAsync(CurrentColumnIndex, FilterOperator.Less))
                    }
                },
                Item("升序排序", () => SortCurrent(tab, false), CurrentColumnIndex >= 0),
                Item("降序排序", () => SortCurrent(tab, true), CurrentColumnIndex >= 0),
                Item("移除排序", () => SortCurrent(tab, null), tab.ActiveOrder.Length > 0),
                new Separator(),
                Item("复制", () => _ = CopyAsync(), hasRow, "Ctrl+C"),
                new MenuItem
                {
                    Header = "复制为",
                    IsEnabled = hasRow,
                    ItemsSource = new List<Control>
                    {
                        Item("INSERT 语句", () => _ = CopyAsAsync("insert")),
                        Item("UPDATE 语句", () => _ = CopyAsAsync("update"), !tab.IsView),
                        new Separator(),
                        Item("制表符分隔值（仅数据）", () => _ = CopyAsAsync("data")),
                        Item("制表符分隔值（仅字段名）", () => _ = CopyAsAsync("names")),
                        Item("制表符分隔值（字段名和数据）", () => _ = CopyAsAsync("namesdata"))
                    }
                },
                Item("粘贴", () => _ = PasteAsync(), editable, "Ctrl+V"),
                Item("全选", () => _range.SelectAll(), tab.Rows.Count > 0, "Ctrl+A"),
                new Separator(),
                Item("查找...", () => OpenFind(), true, "Ctrl+F"),
                Item("替换...", () => OpenFind(replace: true), editable, "Ctrl+H"),
                new Separator(),
                Item("添加记录", AddRecord, editable, "Insert"),
                Item("删除记录", DeleteSelected, editable && hasRow, "Ctrl+Delete"),
                new Separator(),
                Item("应用更改", () => tab.ApplyChangesCommand.Execute(null), tab.HasChanges, "Ctrl+S"),
                Item("放弃更改", () => tab.DiscardChangesCommand.Execute(null), tab.HasChanges),
                Item("刷新", () => tab.LoadCommand.Execute(null), true, "F5")
            }
        };
        LastContextMenu = menu;
        menu.Open(_grid);
    }

    /// <summary>整个数据页范围内的快捷键（焦点在查找框里也生效）。</summary>
    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (Tab is not { } tab) return;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        switch (e.Key)
        {
            case Key.F when ctrl:
                OpenFind();
                e.Handled = true;
                break;
            case Key.H when ctrl:
                OpenFind(replace: true);
                e.Handled = true;
                break;
            case Key.F3:
                if (!tab.ShowFind || tab.FindText.Length == 0) OpenFind();
                else FindNext(e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                e.Handled = true;
                break;
            case Key.Escape when tab.ShowFind:
                CloseFind();
                e.Handled = true;
                break;
        }
    }

    private void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        if (Tab is not { } tab) return;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        // 单元格正在编辑时，复制粘贴全选交给编辑框
        var editing = e.Source is TextBox;
        switch (e.Key)
        {
            case Key.S when ctrl:
                _grid.CommitEdit();
                if (tab.ApplyChangesCommand.CanExecute(null)) tab.ApplyChangesCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.C when ctrl && !editing:
                _ = CopyAsync();
                e.Handled = true;
                break;
            case Key.V when ctrl && !editing:
                _ = PasteAsync();
                e.Handled = true;
                break;
            case Key.A when ctrl && !editing:
                _range.SelectAll();
                e.Handled = true;
                break;
            case Key.Delete when ctrl:
                DeleteSelected();
                e.Handled = true;
                break;
            case Key.Insert:
                AddRecord();
                e.Handled = true;
                break;
            case Key.F5:
                tab.LoadCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }
}
