using System.Linq;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Oarloom.App.ViewModels;

namespace Oarloom.App.Views;

public partial class RunSqlFileWindow : Window
{
    public RunSqlFileWindow() : this(null) { }

    public RunSqlFileWindow(RunSqlFileViewModel? vm)
    {
        AvaloniaXamlLoader.Load(this);
        DataContext = vm;
        if (vm is not null)
        {
            vm.PickFile = async () =>
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "选择 SQL 文件",
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("SQL 脚本文件") { Patterns = new[] { "*.sql" } },
                        new FilePickerFileType("全部文件") { Patterns = new[] { "*" } }
                    }
                });
                return files.Count > 0 ? files[0].TryGetLocalPath() : null;
            };
            // 日志追加时滚到末尾
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(RunSqlFileViewModel.Log) && this.FindControl<TextBox>("LogBox") is { } box)
                    box.CaretIndex = box.Text?.Length ?? 0;
            };
        }
        this.FindControl<Button>("CloseButton")!.Click += (_, _) => Close();
        // 运行中不允许关窗，免得后台还在执行却看不到
        Closing += (_, e) => { if (vm?.IsRunning == true) e.Cancel = true; };
    }
}
