using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Oarloom.App.ViewModels.Tabs;

namespace Oarloom.App.Views;

/// <summary>
/// 索引 / 外键的字段选择对话框：左边可选字段，右边已选字段（可调顺序；索引还能设前缀长度和降序）。
/// 设计表里点「字段」格右侧「…」弹出的窗口。
/// </summary>
public static partial class ColumnPickerDialog
{
    private sealed partial class Picked : ObservableObject
    {
        [ObservableProperty] private string _name = "";
        [ObservableProperty] private string _prefix = "";
        [ObservableProperty] private bool _descending;
    }

    public static async Task<IReadOnlyList<IndexColumnChoice>?> ShowAsync(Window owner, string title,
        IReadOnlyList<string> available, IReadOnlyList<IndexColumnChoice> selected, bool withOptions)
    {
        var app = Application.Current!;
        var chosen = new ObservableCollection<Picked>(selected.Select(s => new Picked { Name = s.Name, Prefix = s.Prefix, Descending = s.Descending }));
        var pool = new ObservableCollection<string>(available.Where(a => chosen.All(c => c.Name != a)));

        var left = new ListBox { ItemsSource = pool, SelectionMode = SelectionMode.Multiple };
        var right = new DataGrid
        {
            ItemsSource = chosen, AutoGenerateColumns = false, CanUserSortColumns = false, HeadersVisibility = DataGridHeadersVisibility.Column,
            SelectionMode = DataGridSelectionMode.Single
        };
        right.Columns.Add(new DataGridTextColumn { Header = "字段", Binding = new Avalonia.Data.Binding("Name"), IsReadOnly = true, Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        if (withOptions)
        {
            right.Columns.Add(new DataGridTextColumn { Header = "前缀长度", Binding = new Avalonia.Data.Binding("Prefix") { Mode = Avalonia.Data.BindingMode.TwoWay }, Width = new DataGridLength(80) });
            right.Columns.Add(new DataGridCheckBoxColumn { Header = "降序", Binding = new Avalonia.Data.Binding("Descending") { Mode = Avalonia.Data.BindingMode.TwoWay }, Width = new DataGridLength(56) });
        }

        Button Btn(string text) => new() { Content = text, Width = 72, Height = 26, HorizontalContentAlignment = HorizontalAlignment.Center };
        var add = Btn("添加 →");
        var remove = Btn("← 移除");
        var up = Btn("上移");
        var down = Btn("下移");
        add.Click += (_, _) =>
        {
            foreach (var name in left.SelectedItems!.Cast<string>().ToList()) { pool.Remove(name); chosen.Add(new Picked { Name = name }); }
        };
        left.DoubleTapped += (_, _) => { if (left.SelectedItem is string name) { pool.Remove(name); chosen.Add(new Picked { Name = name }); } };
        remove.Click += (_, _) =>
        {
            if (right.SelectedItem is not Picked p) return;
            chosen.Remove(p);
            // 放回左侧时保持表里的原顺序
            var index = available.ToList().IndexOf(p.Name);
            var at = pool.TakeWhile(x => available.ToList().IndexOf(x) < index).Count();
            pool.Insert(at, p.Name);
        };
        up.Click += (_, _) => { if (right.SelectedItem is Picked p && chosen.IndexOf(p) > 0) { var i = chosen.IndexOf(p); chosen.Move(i, i - 1); right.SelectedItem = p; } };
        down.Click += (_, _) => { if (right.SelectedItem is Picked p && chosen.IndexOf(p) < chosen.Count - 1) { var i = chosen.IndexOf(p); chosen.Move(i, i + 1); right.SelectedItem = p; } };

        var middle = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0) };
        middle.Children.AddRange(new Control[] { add, remove, new Border { Height = 12 }, up, down });

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,1.4*"), Margin = new Thickness(14, 12) };
        body.Children.Add(Framed(left, "可选字段"));
        Grid.SetColumn(middle, 1); body.Children.Add(middle);
        var rightFrame = Framed(right, "已选字段（按顺序）");
        Grid.SetColumn(rightFrame, 2); body.Children.Add(rightFrame);

        var dlg = new Window
        {
            Title = title, Width = withOptions ? 620 : 520, Height = 380, CanResize = true, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = owner.FontFamily, FontSize = owner.FontSize,
            Background = (IBrush?)app.FindResource("ChromeBrush")
        };
        var ok = new Button { Content = "确定", Width = 76, Height = 26, IsDefault = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        var cancel = new Button { Content = "取消", Width = 76, Height = 26, IsCancel = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        IReadOnlyList<IndexColumnChoice>? result = null;
        ok.Click += (_, _) =>
        {
            right.CommitEdit();
            result = chosen.Select(c => new IndexColumnChoice(c.Name, c.Prefix.Trim(), c.Descending)).ToList();
            dlg.Close();
        };
        cancel.Click += (_, _) => dlg.Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.AddRange(new Control[] { ok, cancel });
        var footer = new Border
        {
            BorderBrush = (IBrush?)app.FindResource("BorderStrongBrush"), BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(14, 10), Child = buttons
        };
        var root = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(body);
        dlg.Content = root;

        await dlg.ShowDialog(owner);
        return result;
    }

    private static Control Framed(Control inner, string caption)
    {
        var app = Application.Current!;
        var dock = new DockPanel();
        var label = new TextBlock { Text = caption, Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(label, Dock.Top);
        dock.Children.Add(label);
        dock.Children.Add(new Border
        {
            BorderBrush = (IBrush?)app.FindResource("BorderStrongBrush"), BorderThickness = new Thickness(1),
            Background = (IBrush?)app.FindResource("ContentBrush"), Child = inner
        });
        return dock;
    }
}
