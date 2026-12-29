using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Oarloom.App.ViewModels.Tabs;

namespace Oarloom.App.Views;

public partial class FindInDatabaseView : UserControl
{
    public FindInDatabaseView()
    {
        AvaloniaXamlLoader.Load(this);
        var box = this.FindControl<TextBox>("SearchBox")!;
        box.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || DataContext is not FindInDatabaseTab tab) return;
            e.Handled = true;
            if (tab.SearchCommand.CanExecute(null)) tab.SearchCommand.Execute(null);
        }, RoutingStrategies.Tunnel);
        this.FindControl<RadioButton>("StructureRadio")!.IsCheckedChanged += (s, _) =>
        {
            if (DataContext is FindInDatabaseTab tab && s is RadioButton { IsChecked: true }) tab.SearchData = false;
        };
        this.FindControl<DataGrid>("ResultGrid")!.DoubleTapped += (_, _) =>
        {
            if (DataContext is FindInDatabaseTab tab) tab.OpenCommand.Execute(tab.SelectedResult);
        };
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        this.FindControl<TextBox>("SearchBox")?.Focus();
    }
}
