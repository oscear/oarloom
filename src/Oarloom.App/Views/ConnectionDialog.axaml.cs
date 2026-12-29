using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Oarloom.App.ViewModels;
using Oarloom.Core.Abstractions;
using Oarloom.Core.Drivers;

namespace Oarloom.App.Views;

public partial class ConnectionDialog : Window
{
    public ConnectionProfile? Result { get; private set; }

    private static readonly FilePickerFileType SqliteFiles = new("SQLite 数据库")
    {
        Patterns = new[] { "*.db", "*.sqlite", "*.sqlite3", "*.db3", "*.s3db" },
        AppleUniformTypeIdentifiers = new[] { "public.database" },
        MimeTypes = new[] { "application/vnd.sqlite3", "application/x-sqlite3" }
    };

    public ConnectionDialog() : this(null) { }

    public ConnectionDialog(ConnectionProfile? existing)
    {
        InitializeComponent();
        DataContext = existing is null ? new ConnectionDialogViewModel() : new ConnectionDialogViewModel(existing);
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private ConnectionDialogViewModel? Vm => DataContext as ConnectionDialogViewModel;

    private async void OnOk(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) { Close(null); return; }
        if (vm.Validate() is { } problem)
        {
            await Dialogs.AlertAsync(this, "连接", problem);
            return;
        }
        Result = vm.ToProfile();
        Close(Result);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    /// <summary>当前路径所在的目录，作为文件对话框的起始位置；没有就用系统默认。</summary>
    private async Task<IStorageFolder?> StartFolderAsync()
    {
        var path = SqliteDriver.NormalizePath(Vm?.Database);
        var dir = path.Length == 0 ? null : Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
        try { return await StorageProvider.TryGetFolderFromPathAsync(dir); }
        catch { return null; }
    }

    private async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择 SQLite 数据库文件",
                AllowMultiple = false,
                SuggestedStartLocation = await StartFolderAsync(),
                FileTypeFilter = new[] { SqliteFiles, FilePickerFileTypes.All }
            });
            var picked = files.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrEmpty(picked)) return;
            vm.Database = picked;
            if (string.IsNullOrWhiteSpace(vm.Name)) vm.Name = Path.GetFileNameWithoutExtension(picked);
            vm.TestResult = "";
        }
        catch (Exception ex)
        {
            await Dialogs.AlertAsync(this, "选择文件", ex.Message);
        }
    }

    private async void OnCreate(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "新建 SQLite 数据库文件",
                SuggestedStartLocation = await StartFolderAsync(),
                SuggestedFileName = string.IsNullOrWhiteSpace(vm.Name) ? "new.db" : vm.Name + ".db",
                DefaultExtension = "db",
                FileTypeChoices = new[] { SqliteFiles, FilePickerFileTypes.All },
                ShowOverwritePrompt = true
            });
            var path = file?.TryGetLocalPath();
            if (string.IsNullOrEmpty(path)) return;
            // 用户在覆盖提示里点了「是」，就按他的意思从空库重来
            if (File.Exists(path)) File.Delete(path);
            SqliteDriver.CreateDatabaseFile(path);
            vm.Database = path;
            if (string.IsNullOrWhiteSpace(vm.Name)) vm.Name = Path.GetFileNameWithoutExtension(path);
            vm.TestOk = true;
            vm.TestResult = "已创建空库：" + path;
        }
        catch (Exception ex)
        {
            await Dialogs.AlertAsync(this, "新建数据库", ex.Message);
        }
    }
}
