using System.Text;

namespace Oarloom.Core.Import;

/// <summary>
/// 文本文件编码：SQL 文件、CSV 导入共用。国内用户的文件大量是 GBK，自动识别规则：
/// BOM 优先；没有 BOM 时取开头一段按严格 UTF-8 解码，能解开就是 UTF-8，否则按 GB18030（兼容 GBK / GB2312）。
/// 自动识别总有误判的可能，界面上始终允许手选。
/// </summary>
public static class TextEncodings
{
    public const string Auto = "自动识别";

    static TextEncodings() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static IReadOnlyList<string> Names { get; } = [Auto, "UTF-8", "GBK", "UTF-16 LE", "UTF-16 BE", "Big5", "ISO-8859-1"];

    public static Encoding Get(string name) => name switch
    {
        "UTF-8" => new UTF8Encoding(false),
        "GBK" => Encoding.GetEncoding("GB18030"),
        "UTF-16 LE" => Encoding.Unicode,
        "UTF-16 BE" => Encoding.BigEndianUnicode,
        "Big5" => Encoding.GetEncoding("big5"),
        "ISO-8859-1" => Encoding.Latin1,
        _ => new UTF8Encoding(false)
    };

    /// <summary>识别编码；流必须可 Seek，识别后回到原位置。</summary>
    public static Encoding Detect(Stream stream)
    {
        var origin = stream.Position;
        var buffer = new byte[64 * 1024];
        var n = 0;
        int read;
        while (n < buffer.Length && (read = stream.Read(buffer, n, buffer.Length - n)) > 0) n += read;
        stream.Position = origin;
        return Detect(buffer.AsSpan(0, n), atEnd: n < buffer.Length);
    }

    public static Encoding Detect(ReadOnlySpan<byte> head, bool atEnd)
    {
        if (head.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) return new UTF8Encoding(true);
        if (head.StartsWith(new byte[] { 0xFF, 0xFE })) return Encoding.Unicode;
        if (head.StartsWith(new byte[] { 0xFE, 0xFF })) return Encoding.BigEndianUnicode;

        // 截断处可能切在一个多字节字符中间：往回退到字符边界再判断
        var length = head.Length;
        if (!atEnd)
        {
            var back = 0;
            while (back < 3 && length - back - 1 >= 0 && (head[length - back - 1] & 0xC0) == 0x80) back++;
            if (length - back - 1 >= 0 && head[length - back - 1] >= 0xC0) length -= back + 1;
        }
        try
        {
            new UTF8Encoding(false, throwOnInvalidBytes: true).GetCharCount(head[..length]);
            return new UTF8Encoding(false);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding("GB18030");
        }
    }

    /// <summary>按名称打开读取器（自动识别时先探测）。</summary>
    public static StreamReader OpenReader(string path, string encodingName, int bufferSize = 1 << 16)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize);
        var encoding = encodingName == Auto ? Detect(stream) : Get(encodingName);
        return new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true, bufferSize);
    }

    /// <summary>显示用的编码名。</summary>
    public static string DisplayName(Encoding e) => e.CodePage switch
    {
        65001 => "UTF-8",
        54936 or 936 => "GBK",
        1200 => "UTF-16 LE",
        1201 => "UTF-16 BE",
        950 => "Big5",
        28591 => "ISO-8859-1",
        _ => e.WebName
    };
}
