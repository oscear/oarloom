using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using Oarloom.App.ViewModels;
using Oarloom.Core.Export;

namespace Oarloom.App.Views;

public partial class ExportWizard : Window
{
    public ExportWizard() : this(new ExportWizardViewModel(Array.Empty<ExportItem>())) { }

    public ExportWizard(ExportWizardViewModel vm)
    {
        AvaloniaXamlLoader.Load(this);
        DataContext = vm;
        vm.PickFolder = async current =>
        {
            var start = await StorageProvider.TryGetFolderFromPathAsync(current);
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择导出文件夹", AllowMultiple = false, SuggestedStartLocation = start
            });
            return picked.FirstOrDefault()?.TryGetLocalPath();
        };

        // 导出中关窗口等于取消
        Closing += (_, _) => { if (vm.IsRunning) vm.StopCommand.Execute(null); };

        // 单选按钮按当前格式预先勾上
        Opened += (_, _) =>
        {
            foreach (var rb in this.GetLogicalDescendants().OfType<RadioButton>())
                rb.IsChecked = rb.Tag is ExportFormat f && f == vm.Format;
        };
    }

    private ExportWizardViewModel Vm => (ExportWizardViewModel)DataContext!;

    private void OnFormatChecked(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: true, Tag: ExportFormat f }) Vm.Format = f;
    }

    private void OnOpenFolder(object? sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = Vm.OutputFolder, UseShellExecute = true });
        }
        catch
        {
            // 没有关联的文件管理器（如服务器环境）时忽略
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}

public sealed class ExportFormatNameConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is ExportFormat f ? f.DisplayName() : value;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
