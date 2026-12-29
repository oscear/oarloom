using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Oarloom.App.ViewModels;
using Oarloom.App.Views;

namespace Oarloom.App;

public partial class App : Application
{
    public override void Initialize()
    {
        // 界面文字统一中文：第三方控件（AvaloniaEdit 搜索面板等）按界面区域取资源，不跟随系统语言
        var zh = System.Globalization.CultureInfo.GetCultureInfo("zh-Hans");
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = zh;
        System.Globalization.CultureInfo.CurrentUICulture = zh;
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow
            {
                DataContext = new MainViewModel(),
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
