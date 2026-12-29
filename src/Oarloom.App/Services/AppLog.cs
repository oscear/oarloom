using System;
using System.IO;

namespace Oarloom.App.Services;

/// <summary>
/// 错误日志：%APPDATA%\Oarloom\logs\yyyy-MM-dd.log。
/// 用户在自己的环境里碰到「点了没反应」时，把这个文件发过来就能看到真实报错。
/// 默认关闭。启用后错误细节可能含路径、连接信息或语句，请先脱敏。
/// </summary>
public static class AppLog
{
    private static readonly object Sync = new();

    public static string Directory => Path.Combine(
        AppPaths.Root, "logs");

    public static void Error(string where, Exception ex) => Error(where, ex.ToString());

    public static void Error(string where, string message)
    {
        if (Environment.GetEnvironmentVariable("OARLOOM_ERROR_LOG") != "1") return;
        try
        {
            lock (Sync)
            {
                System.IO.Directory.CreateDirectory(Directory);
                File.AppendAllText(Path.Combine(Directory, $"{DateTime.Now:yyyy-MM-dd}.log"),
                    $"[{DateTime.Now:HH:mm:ss.fff}] {where}\n{message}\n\n");
            }
        }
        catch
        {
            // 日志写不进去（只读目录等）不能反过来让程序出错
        }
    }
}
