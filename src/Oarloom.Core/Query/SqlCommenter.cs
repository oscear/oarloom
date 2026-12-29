namespace Oarloom.Core.Query;

/// <summary>
/// 编辑器 Ctrl+/：选中的各行都已注释就取消注释，否则全部加上「-- 」。
/// 注释符统一对齐到这些行里最小的缩进处，和 VS Code 一样。
/// </summary>
public static class SqlCommenter
{
    public static string ToggleLineComments(string text)
    {
        var lines = text.Split('\n');
        var code = lines.Where(l => l.Trim().Length > 0).ToList();
        if (code.Count == 0) return text;

        var allCommented = code.All(l => l.TrimStart().StartsWith("--", StringComparison.Ordinal));
        if (allCommented)
        {
            for (var i = 0; i < lines.Length; i++)
            {
                var l = lines[i];
                var idx = l.IndexOf("--", StringComparison.Ordinal);
                if (idx < 0 || l[..idx].Trim().Length > 0) continue;
                var cut = idx + 2 < l.Length && l[idx + 2] == ' ' ? 3 : 2;
                lines[i] = l[..idx] + l[(idx + cut)..];
            }
        }
        else
        {
            var indent = code.Min(l => l.Length - l.TrimStart(' ', '\t').Length);
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Trim().Length == 0) continue;
                lines[i] = lines[i][..indent] + "-- " + lines[i][indent..];
            }
        }
        return string.Join('\n', lines);
    }
}
