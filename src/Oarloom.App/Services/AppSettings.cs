using System;
using System.IO;
using System.Text.Json;

namespace Oarloom.App.Services;

/// <summary>
/// 界面选项，存在 %APPDATA%\Oarloom\settings.json。
/// 只放「用户勾过就该记住」的东西，连接信息仍在 connections.json 里。
/// </summary>
public sealed class AppSettings
{
    /// <summary>
    /// 数据网格的列头是否在字段名下面再显示一行类型。
    /// 可从工作区菜单切换。
    /// </summary>
    public bool ShowColumnTypes { get; set; }

    private static readonly string Path_ = Path.Combine(
        AppPaths.Root, "settings.json");

    private static AppSettings? _current;

    public static AppSettings Current => _current ??= Load();

    private static AppSettings Load()
    {
        try
        {
            if (File.Exists(Path_))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Path_)) ?? new AppSettings();
        }
        catch (Exception ex)
        {
            AppLog.Error("读取设置", ex);
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path_)!);
            File.WriteAllText(Path_, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            AppLog.Error("保存设置", ex);
        }
    }
}
