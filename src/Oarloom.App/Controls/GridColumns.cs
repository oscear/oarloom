using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;
using Oarloom.App.ViewModels.Tabs;
using Oarloom.Core.Abstractions;

namespace Oarloom.App.Controls;

/// <summary>列头上的类型说明和主键标记（表数据页用；查询结果不显示）。</summary>
public sealed record ColumnHeaderInfo(string Type, bool IsKey, bool? Descending = null, string? Comment = null);

/// <summary>
/// 给 DataGrid 按运行时拿到的列信息动态建列。
///
/// 做成附加属性而不是派生一个 DataGrid 子类，是因为 Avalonia 的 ControlTheme 按精确类型匹配，
/// 派生类拿不到 DataGrid 自带的模板，界面会整块空白。附加属性作用在原生 DataGrid 上，没有这个问题。
///
/// 显示规则：数字列右对齐，NULL 灰色；表数据页的列头两行，字段名下面是类型，主键带钥匙。
/// </summary>
public static class GridColumns
{
    public static readonly AttachedProperty<IReadOnlyList<ResultColumn>?> SourceProperty =
        AvaloniaProperty.RegisterAttached<DataGrid, IReadOnlyList<ResultColumn>?>("Source", typeof(GridColumns));

    public static readonly AttachedProperty<IReadOnlyList<ColumnHeaderInfo>?> HeaderInfoProperty =
        AvaloniaProperty.RegisterAttached<DataGrid, IReadOnlyList<ColumnHeaderInfo>?>("HeaderInfo", typeof(GridColumns));

    /// <summary>设为 True 时给网格挂上单元格区域选择（查询结果网格用；表数据页自己创建）。</summary>
    public static readonly AttachedProperty<bool> RangeSelectionProperty =
        AvaloniaProperty.RegisterAttached<DataGrid, bool>("RangeSelection", typeof(GridColumns));

    private static readonly AttachedProperty<CellRangeSelector?> SelectorProperty =
        AvaloniaProperty.RegisterAttached<DataGrid, CellRangeSelector?>("Selector", typeof(GridColumns));

    public static void SetRangeSelection(DataGrid grid, bool value) => grid.SetValue(RangeSelectionProperty, value);
    public static bool GetRangeSelection(DataGrid grid) => grid.GetValue(RangeSelectionProperty);
    public static CellRangeSelector? GetSelector(DataGrid grid) => grid.GetValue(SelectorProperty);

    static GridColumns()
    {
        RangeSelectionProperty.Changed.AddClassHandler<DataGrid>((grid, e) =>
        {
            if (e.NewValue is true && grid.GetValue(SelectorProperty) is null)
                grid.SetValue(SelectorProperty, new CellRangeSelector(grid));
        });
        SourceProperty.Changed.AddClassHandler<DataGrid>((grid, e) =>
            Rebuild(grid, e.NewValue as IReadOnlyList<ResultColumn>));
        HeaderInfoProperty.Changed.AddClassHandler<DataGrid>((grid, _) => UpdateHeaders(grid));
    }

    public static void SetSource(DataGrid grid, IReadOnlyList<ResultColumn>? value) => grid.SetValue(SourceProperty, value);
    public static IReadOnlyList<ResultColumn>? GetSource(DataGrid grid) => grid.GetValue(SourceProperty);
    public static void SetHeaderInfo(DataGrid grid, IReadOnlyList<ColumnHeaderInfo>? value) => grid.SetValue(HeaderInfoProperty, value);
    public static IReadOnlyList<ColumnHeaderInfo>? GetHeaderInfo(DataGrid grid) => grid.GetValue(HeaderInfoProperty);

    private static void Rebuild(DataGrid grid, IReadOnlyList<ResultColumn>? cols)
    {
        grid.Columns.Clear();
        if (cols is null) return;

        for (var i = 0; i < cols.Count; i++)
        {
            var c = cols[i];
            grid.Columns.Add(new ValueColumn(IsNumeric(c.ClrType))
            {
                Header = c.Name,
                // GridRow 暴露 string this[int]，这里按列序号绑到索引器；网格可编辑时写回索引器
                Binding = new Binding($"[{i}]") { Mode = BindingMode.TwoWay },
                // 二进制列只显示前几个字节的十六进制，不支持在格子里改
                IsReadOnly = c.ClrType == typeof(byte[]),
                SortMemberPath = c.Name,
                Width = new DataGridLength(EstimateWidth(c), DataGridLengthUnitType.Pixel)
            });
        }
        UpdateHeaders(grid);
    }

    /// <summary>列头：字段名（主键前加钥匙），下面一行灰色小字写类型。</summary>
    private static void UpdateHeaders(DataGrid grid)
    {
        var cols = GetSource(grid);
        var info = GetHeaderInfo(grid);
        if (cols is null) return;
        for (var i = 0; i < grid.Columns.Count && i < cols.Count; i++)
        {
            var name = grid.Columns[i].Header is StackPanel sp && sp.Tag is string n ? n : cols[i].Name;
            if (info is null || i >= info.Count)
            {
                grid.Columns[i].Header = name;
                continue;
            }
            var panel = new StackPanel { Spacing = 0, Tag = name };
            var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
            if (info[i].IsKey)
                title.Children.Add(new TextBlock { Text = "🔑", FontSize = 10, VerticalAlignment = VerticalAlignment.Center });
            var arrow = info[i].Descending switch { true => " ↓", false => " ↑", _ => "" };
            title.Children.Add(new TextBlock { Text = name + arrow, FontWeight = FontWeight.SemiBold });
            panel.Children.Add(title);
            // 类型那一行按「查看 → 显示列类型」开关来：关着时 Type 传空串，列头就只有字段名
            if (info[i].Type.Length > 0)
                panel.Children.Add(new TextBlock { Text = info[i].Type, FontSize = 10.5, Foreground = new SolidColorBrush(Color.Parse("#8A8F96")) });
            // 悬停显示字段的完整信息（列宽窄时类型、注释看不全）
            ToolTip.SetTip(panel, $"{name}{(info[i].Type.Length > 0 ? $"\n类型：{info[i].Type}" : "")}{(info[i].IsKey ? "\n主键" : "")}{(string.IsNullOrEmpty(info[i].Comment) ? "" : $"\n{info[i].Comment}")}");
            grid.Columns[i].Header = panel;
        }
    }

    public static bool IsNumeric(Type t)
    {
        t = Nullable.GetUnderlyingType(t) ?? t;
        return t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) || t == typeof(sbyte)
               || t == typeof(uint) || t == typeof(ulong) || t == typeof(ushort)
               || t == typeof(decimal) || t == typeof(double) || t == typeof(float);
    }

    /// <summary>按列名长度和数据类型给个合理初始宽度，省得每次都手动拉。</summary>
    private static double EstimateWidth(ResultColumn c)
    {
        var byName = Math.Clamp(c.Name.Length * 9 + 30, 70, 260);
        var byType = c.Name.Contains("email", StringComparison.OrdinalIgnoreCase) ? 224
                   : c.ClrType == typeof(bool) ? 60
                   : c.ClrType == typeof(DateTime) ? 185
                   : c.ClrType == typeof(int) || c.ClrType == typeof(long) ? 90
                   : 160;
        return Math.Max(byName, Math.Min(byType, 260));
    }

    /// <summary>
    /// 在原生文本列上只改显示：数字右对齐、NULL 灰色。编辑仍走文本列自己的编辑框，结束编辑才提交，Esc 可撤销。
    /// </summary>
    private sealed class ValueColumn(bool numeric) : DataGridTextColumn
    {
        private static readonly IBrush NullForeground = new SolidColorBrush(Color.Parse("#A0A0A0"));
        private static readonly IBrush ValueForeground = new SolidColorBrush(Color.Parse("#1A1A1A"));
        private static readonly IValueConverter NullBrush = new FuncValueConverter<string?, IBrush>(text =>
            text == GridRow.NullText ? NullForeground : ValueForeground);

        protected override Control GenerateElement(DataGridCell cell, object dataItem)
        {
            var element = base.GenerateElement(cell, dataItem);
            if (element is TextBlock tb)
            {
                if (numeric) tb.TextAlignment = TextAlignment.Right;
                if (Binding is Binding b)
                    tb.Bind(TextBlock.ForegroundProperty, new Binding(b.Path) { Converter = NullBrush });
            }
            return element;
        }
    }
}
