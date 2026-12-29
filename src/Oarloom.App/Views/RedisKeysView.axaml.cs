using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Oarloom.App.ViewModels.Tabs;

namespace Oarloom.App.Views;

/// <summary>Redis 键浏览视图。快捷键：F5 刷新、Delete 删除键、回车应用键名模式。</summary>
public partial class RedisKeysView : UserControl
{
    public RedisKeysView()
    {
        AvaloniaXamlLoader.Load(this);
        var pattern = this.FindControl<TextBox>("PatternBox")!;
        pattern.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || DataContext is not RedisKeysTab tab) return;
            e.Handled = true;
            tab.ApplyPatternCommand.Execute(null);
        }, RoutingStrategies.Tunnel);

        this.FindControl<Button>("ConsoleButton")!.Click += (_, _) => OpenConsole?.Invoke(DataContext as RedisKeysTab);

        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (DataContext is not RedisKeysTab tab || e.Source is TextBox) return;
            if (e.Key == Key.F5) { tab.LoadCommand.Execute(null); e.Handled = true; }
            else if (e.Key == Key.Delete) { tab.DeleteKeyCommand.Execute(null); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>由主窗口注入：点「命令行」时打开控制台页。</summary>
    public static Action<RedisKeysTab?>? OpenConsole { get; set; }
}
