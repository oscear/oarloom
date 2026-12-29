using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Oarloom.App.ViewModels.Tabs;

namespace Oarloom.App.Views;

/// <summary>Redis 命令行视图：回车执行，上下键翻历史，输出自动滚到底。</summary>
public partial class RedisConsoleView : UserControl
{
    public RedisConsoleView()
    {
        AvaloniaXamlLoader.Load(this);
        var box = this.FindControl<TextBox>("CommandBox")!;
        box.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (DataContext is not RedisConsoleTab tab) return;
            switch (e.Key)
            {
                case Key.Enter:
                    e.Handled = true;
                    tab.RunCommand.Execute(null);
                    break;
                case Key.Up:
                    e.Handled = true;
                    tab.HistoryStep(-1);
                    break;
                case Key.Down:
                    e.Handled = true;
                    tab.HistoryStep(1);
                    break;
            }
        }, RoutingStrategies.Tunnel);

        DataContextChanged += (_, _) =>
        {
            if (DataContext is not RedisConsoleTab tab) return;
            tab.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(RedisConsoleTab.Output)) return;
                if (this.FindControl<TextBox>("OutputBox") is { } output) output.CaretIndex = output.Text?.Length ?? 0;
            };
        };
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        this.FindControl<TextBox>("CommandBox")?.Focus();
    }
}
