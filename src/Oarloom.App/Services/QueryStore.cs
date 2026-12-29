using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Oarloom.Core.Abstractions;

namespace Oarloom.App.Services;

/// <summary>
/// 保存的查询（树上库节点下的「查询」）。每个连接、每个库一个目录：
/// %APPDATA%\Oarloom\queries\连接名_连接ID前8位\库名[\模式名]\*.sql。
/// 用户另存到别处的 .sql 文件不在这里，树上只列这个目录里的。
/// </summary>
public static class QueryStore
{
    public static string Root => Path.Combine(
        AppPaths.Root, "queries");

    public static string DirectoryFor(ConnectionProfile profile, string? database, string? schema)
    {
        var parts = new List<string> { Root, Safe($"{profile.Name}_{profile.Id.ToString("N")[..8]}") };
        if (!string.IsNullOrEmpty(database)) parts.Add(Safe(database));
        if (!string.IsNullOrEmpty(schema)) parts.Add(Safe(schema));
        return Path.Combine(parts.ToArray());
    }

    /// <summary>某个库 / 模式下保存的查询文件，按名字排序。</summary>
    public static IReadOnlyList<string> List(ConnectionProfile profile, string? database, string? schema)
    {
        var dir = DirectoryFor(profile, database, schema);
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        return Directory.EnumerateFiles(dir, "*.sql").OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string PathFor(ConnectionProfile profile, string? database, string? schema, string name)
    {
        var dir = DirectoryFor(profile, database, schema);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, Safe(name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ? name : name + ".sql"));
    }

    /// <summary>这个文件是不是存在「查询」目录里（决定保存后要不要刷新树）。</summary>
    public static bool IsStored(string path) =>
        path.StartsWith(Root, StringComparison.OrdinalIgnoreCase);

    private static string Safe(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "_" : cleaned;
    }
}
