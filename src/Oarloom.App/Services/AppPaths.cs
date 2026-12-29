using System;
using System.IO;

namespace Oarloom.App.Services;

/// <summary>界面测试通过独立根目录隔离配置、查询和日志。</summary>
public static class AppPaths
{
    public static string Root { get; } =
        Environment.GetEnvironmentVariable("OARLOOM_CONFIG_DIR") is { Length: > 0 } path
            ? Path.GetFullPath(path)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Oarloom");
}
