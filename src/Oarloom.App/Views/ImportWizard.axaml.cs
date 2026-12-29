using System;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Oarloom.App.ViewModels;
using Oarloom.Core.Import;

namespace Oarloom.App.Views;

/// <summary>导入格式、导入模式的中文名。</summary>
public sealed class ImportNameConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        ImportFileFormat.Csv => "CSV 文件 (*.csv)",
        ImportFileFormat.Txt => "文本文件 (*.txt)，制表符分隔",
        ImportFileFormat.Excel => "Excel 文件 (*.xlsx)",
        ImportMode m => m.DisplayName(),
        _ => value?.ToString()
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public partial class ImportWizard : Window
{
    public ImportWizard() : this(null) { }

    public ImportWizard(ImportWizardViewModel? vm)
    {
        AvaloniaXamlLoader.Load(this);
        DataContext = vm;
        if (vm is not null)
        {
            vm.PickFile = async format =>
            {
                var type = format == ImportFileFormat.Excel
                    ? new FilePickerFileType("Excel 文件") { Patterns = new[] { "*.xlsx" } }
                    : new FilePickerFileType("文本文件") { Patterns = new[] { "*.csv", "*.txt", "*.tsv" } };
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "选择要导入的文件",
                    FileTypeFilter = new[] { type, new FilePickerFileType("全部文件") { Patterns = new[] { "*" } } }
                });
                return files.Count > 0 ? files[0].TryGetLocalPath() : null;
            };
            vm.PropertyChanged += (_, e) =>
            {
                // 单选按钮组和 VM 同步（格式、模式在切步骤时重新勾选）
                if (e.PropertyName is nameof(ImportWizardViewModel.Step) or nameof(ImportWizardViewModel.Format) or nameof(ImportWizardViewModel.Mode) or nameof(ImportWizardViewModel.HasKey))
                    SyncRadios();
            };
        }
        this.FindControl<Button>("CloseButton")!.Click += (_, _) => Close();
        this.FindControl<RadioButton>("NewTableRadio")!.IsCheckedChanged += (s, _) =>
        {
            if (s is RadioButton { IsChecked: true } && DataContext is ImportWizardViewModel m) m.UseExistingTable = false;
        };
        Opened += (_, _) => SyncRadios();
        Closing += (_, e) => { if (vm?.IsRunning == true) e.Cancel = true; };
    }

    private ImportWizardViewModel? Vm => DataContext as ImportWizardViewModel;

    private void SyncRadios()
    {
        if (Vm is not { } vm) return;
        foreach (var rb in this.GetLogicalDescendants<RadioButton>())
        {
            switch (rb.Tag)
            {
                case ImportFileFormat f:
                    rb.IsChecked = f == vm.Format;
                    break;
                case ImportMode m:
                    rb.IsChecked = m == vm.Mode;
                    rb.IsEnabled = vm.HasKey || !m.NeedsKey();
                    break;
            }
        }
    }

    private void OnFormatChecked(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: true, Tag: ImportFileFormat f } && Vm is { } vm) vm.Format = f;
    }

    private void OnModeChecked(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: true, Tag: ImportMode m } && Vm is { } vm) vm.Mode = m;
    }
}

internal static class LogicalTreeHelpers
{
    public static System.Collections.Generic.IEnumerable<T> GetLogicalDescendants<T>(this Avalonia.LogicalTree.ILogical root) =>
        System.Linq.Enumerable.OfType<T>(Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(root));
}
