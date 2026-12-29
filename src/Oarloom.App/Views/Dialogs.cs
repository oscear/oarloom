using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Oarloom.App.Views;

/// <summary>
/// 确认框、提示框、输入框。都是纯代码建的小窗口，不值得各写一份 XAML。
/// 确认、提示与文本输入共用一个对话框。
/// </summary>
public static class Dialogs
{
    public static async Task<bool> ConfirmAsync(Window owner, string title, string message)
        => await ShowAsync(owner, title, message, "IcoInfo", "AccentBrush", showCancel: true, input: null) is not null;

    public static Task AlertAsync(Window owner, string title, string message)
        => ShowAsync(owner, title, message, "IcoInfo", "AccentBrush", showCancel: false, input: null);

    public static Task<string?> PromptAsync(Window owner, string title, string label, string initial)
        => ShowAsync(owner, title, label, null, null, showCancel: true, input: initial);

    /// <summary>返回 null 表示取消；确认时返回输入框内容（无输入框时返回空串）。</summary>
    private static Task<string?> ShowAsync(Window owner, string title, string message,
        string? iconKey, string? brushKey, bool showCancel, string? input)
    {
        var dlg = new Window
        {
            Title = title,
            Width = 400,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = owner.Background,
            FontFamily = owner.FontFamily,
            FontSize = owner.FontSize
        };

        var app = Application.Current!;
        var body = new DockPanel { Margin = new Thickness(18, 16, 18, 10) };
        if (iconKey is not null && app.TryGetResource(iconKey, null, out var geo)
            && app.TryGetResource(brushKey!, null, out var brush))
        {
            var icon = new Avalonia.Controls.Shapes.Path
            {
                Data = (Geometry)geo!, Fill = (IBrush)brush!, Width = 30, Height = 30,
                Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 14, 0)
            };
            DockPanel.SetDock(icon, Dock.Left);
            body.Children.Add(icon);
        }

        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        TextBox? box = null;
        if (input is not null)
        {
            box = new TextBox { Text = input };
            stack.Children.Add(box);
        }
        body.Children.Add(stack);

        var ok = new Button { Content = "确定", Width = 76, Height = 26, IsDefault = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        var cancel = new Button { Content = "取消", Width = 76, Height = 26, IsCancel = true, IsVisible = showCancel, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Click += (_, _) => dlg.Close(box?.Text ?? "");
        cancel.Click += (_, _) => dlg.Close(null);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var footer = new Border
        {
            Background = (IBrush?)app.FindResource("ChromeBrush"),
            BorderBrush = (IBrush?)app.FindResource("BorderStrongBrush"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(14, 10),
            Child = buttons
        };

        var root = new DockPanel { Background = (IBrush?)app.FindResource("ContentBrush") };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(body);
        dlg.Content = root;

        dlg.Opened += (_, _) =>
        {
            if (box is null) { ok.Focus(); return; }
            box.Focus();
            box.SelectAll();
        };
        dlg.KeyDown += (_, e) => { if (e.Key == Key.Escape) dlg.Close(null); };

        return dlg.ShowDialog<string?>(owner);
    }
}
