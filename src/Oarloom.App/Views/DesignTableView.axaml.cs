using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;
using System.Linq;
using Oarloom.App.ViewModels.Tabs;

namespace Oarloom.App.Views;

/// <summary>设计表页视图：只处理快捷键，其余全部由 DesignTableTab 驱动。</summary>
public partial class DesignTableView : UserControl
{
    public DesignTableView()
    {
        AvaloniaXamlLoader.Load(this);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (DataContext is not DesignTableTab tab) return;
            if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                // 先提交网格里正在编辑的单元格，否则最后一次输入不会进草稿
                foreach (var grid in this.GetLogicalDescendants().OfType<DataGrid>()) grid.CommitEdit();
                if (tab.SaveCommand.CanExecute(null)) tab.SaveCommand.Execute(null);
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
    }
}
