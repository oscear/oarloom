using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Oarloom.App.ViewModels.Tabs;

namespace Oarloom.App.Controls;

/// <summary>
/// 给行选择模式的 DataGrid 加上「单元格区域」选择：
/// 单击定锚点，按住拖动或 Shift+单击扩展，点行头选整行，Ctrl+A 全选。
/// 区域内的单元格加 range 样式类；复制、粘贴、复制为语句都按这个区域来。
/// 行号、列号都是数据上的序号（Rows 下标、Columns 下标），不是可视位置。
/// </summary>
public sealed class CellRangeSelector
{
    private readonly DataGrid _grid;
    private bool _dragging;
    private bool _keyboardMove;

    public CellRangeSelector(DataGrid grid)
    {
        _grid = grid;
        grid.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        grid.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        grid.AddHandler(InputElement.PointerReleasedEvent, (_, _) =>
        {
            // 从当前格开始拖出多格区域时，网格会在松开鼠标后把起点格当成「单击当前格」进入编辑，这里撤销
            if (_dragging && IsMulti) Dispatcher.UIThread.Post(() => { _grid.CancelEdit(); _grid.Focus(); });
            _dragging = false;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        grid.AddHandler(InputElement.KeyDownEvent, (_, e) =>
            _keyboardMove = e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Tab or Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Enter,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        grid.LoadingRow += (_, e) => Dispatcher.UIThread.Post(() => Paint(e.Row), DispatcherPriority.Background);
        grid.CurrentCellChanged += (_, _) =>
        {
            // 键盘移动当前格时，区域跟着收成当前这一格（Shift+方向键扩展交给行选择，不在这里处理）
            if (_dragging || _grid.SelectedItem is not GridRow row) return;
            var r = IndexOf(row);
            var c = _grid.CurrentColumn is { } col ? _grid.Columns.IndexOf(col) : -1;
            if (r < 0 || c < 0 || Active == (r, c)) return;
            // 鼠标操作后网格会延迟把当前格挪到区域里的某一格（拖动结束、右键），这时保留区域；
            // 只有键盘移动当前格才收拢成单格
            var byKeyboard = _keyboardMove;
            _keyboardMove = false;
            if (!byKeyboard && IsMulti && Contains(r, c)) return;
            Set(r, c, r, c);
        };
    }

    public (int Row, int Col)? Anchor { get; private set; }
    public (int Row, int Col)? Active { get; private set; }

    public event Action? Changed;

    private IList<GridRow> Rows => _grid.ItemsSource as IList<GridRow> ?? Array.Empty<GridRow>();

    public int Top => Math.Min(Anchor?.Row ?? -1, Active?.Row ?? -1);
    public int Bottom => Math.Max(Anchor?.Row ?? -1, Active?.Row ?? -1);
    public int Left => Math.Min(Anchor?.Col ?? -1, Active?.Col ?? -1);
    public int Right => Math.Max(Anchor?.Col ?? -1, Active?.Col ?? -1);
    public bool HasRange => Anchor is not null && Active is not null && Top >= 0 && Left >= 0;
    public bool IsMulti => HasRange && (Top != Bottom || Left != Right);

    /// <summary>区域内可见的列序号（隐藏列不参与复制）。</summary>
    public IReadOnlyList<int> Columns =>
        HasRange ? Enumerable.Range(Left, Right - Left + 1).Where(i => i < _grid.Columns.Count && _grid.Columns[i].IsVisible).ToList() : Array.Empty<int>();

    /// <summary>区域内的行（越界的忽略）。</summary>
    public IReadOnlyList<GridRow> RangeRows
    {
        get
        {
            if (!HasRange) return Array.Empty<GridRow>();
            var rows = Rows;
            var list = new List<GridRow>();
            for (var i = Math.Max(0, Top); i <= Bottom && i < rows.Count; i++) list.Add(rows[i]);
            return list;
        }
    }

    public void Set(int row1, int col1, int row2, int col2)
    {
        Anchor = (row1, col1);
        Active = (row2, col2);
        Refresh();
    }

    public void Clear()
    {
        Anchor = Active = null;
        Refresh();
    }

    public void SelectAll()
    {
        if (Rows.Count == 0 || _grid.Columns.Count == 0) return;
        Set(0, 0, Rows.Count - 1, _grid.Columns.Count - 1);
        _grid.SelectAll();
    }

    public bool Contains(int row, int col) => HasRange && row >= Top && row <= Bottom && col >= Left && col <= Right;

    private int IndexOf(GridRow row) => Rows.IndexOf(row);

    /// <summary>坐标下的 (行序号, 列序号)；行头返回列 -1。</summary>
    private (int Row, int Col)? HitTest(Visual? source)
    {
        if (source is null) return null;
        var rowHeader = source.FindAncestorOfType<Avalonia.Controls.Primitives.DataGridRowHeader>(includeSelf: true);
        var dgRow = source.FindAncestorOfType<DataGridRow>(includeSelf: true);
        if (dgRow?.DataContext is not GridRow data) return null;
        var r = IndexOf(data);
        if (r < 0) return null;
        if (rowHeader is not null) return (r, -1);
        var cell = source.FindAncestorOfType<DataGridCell>(includeSelf: true);
        if (cell is null) return null;
        var column = _grid.Columns.FirstOrDefault(c => c.GetCellContent(dgRow)?.FindAncestorOfType<DataGridCell>() == cell);
        return column is null ? null : (r, _grid.Columns.IndexOf(column));
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(_grid);
        var hit = HitTest(e.Source as Visual);
        if (hit is not { } h) return;
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        // 右键点在已选区域内时保持区域，右键菜单作用于整个区域
        if (point.Properties.IsRightButtonPressed)
        {
            if (h.Col >= 0 && Contains(h.Row, h.Col)) return;
            if (h.Col < 0 && HasRange && h.Row >= Top && h.Row <= Bottom && Left == 0 && Right == _grid.Columns.Count - 1) return;
        }

        if (h.Col < 0)
        {
            // 行头：整行
            var last = _grid.Columns.Count - 1;
            if (shift && Anchor is { } a) Set(a.Row, 0, h.Row, last);
            else Set(h.Row, 0, h.Row, last);
            return;
        }

        if (shift && Anchor is { } anchor) { Active = h; Refresh(); }
        else Set(h.Row, h.Col, h.Row, h.Col);
        _dragging = point.Properties.IsLeftButtonPressed;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging || !e.GetCurrentPoint(_grid).Properties.IsLeftButtonPressed) { _dragging = false; return; }
        var visual = _grid.InputHitTest(e.GetPosition(_grid)) as Visual;
        if (HitTest(visual) is not { Col: >= 0 } h || Active == h) return;
        _grid.CancelEdit();
        Active = h;
        Refresh();
    }

    /// <summary>重画全部可见行的区域底色，并让网格的行选择与区域的行保持一致。</summary>
    public void Refresh()
    {
        foreach (var row in _grid.GetVisualDescendants().OfType<DataGridRow>()) Paint(row);
        Changed?.Invoke();
    }

    private void Paint(DataGridRow row)
    {
        var r = row.DataContext is GridRow data ? IndexOf(data) : -1;
        for (var c = 0; c < _grid.Columns.Count; c++)
        {
            if (_grid.Columns[c].GetCellContent(row)?.FindAncestorOfType<DataGridCell>() is not { } cell) continue;
            cell.Classes.Set("range", IsMulti && r >= 0 && Contains(r, c));
        }
    }
}
