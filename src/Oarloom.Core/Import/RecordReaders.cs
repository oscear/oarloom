using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Oarloom.Core.Import;

/// <summary>导入源：CSV / TXT / Excel。一次只读一行，文件多大都不会整份进内存。</summary>
public interface IRecordSource : IDisposable
{
    /// <summary>Excel 的工作表名；CSV 只有一个（文件名）。</summary>
    IReadOnlyList<string> Sheets { get; }
    /// <summary>逐行读出某个工作表，值为 null 表示空单元格。</summary>
    IEnumerable<string?[]> ReadRows(string sheet);
}

public sealed class CsvOptions
{
    public char Delimiter { get; set; } = ',';
    /// <summary>文本限定符，'\0' 表示没有。</summary>
    public char Qualifier { get; set; } = '"';
    public string Encoding { get; set; } = TextEncodings.Auto;
}

/// <summary>
/// RFC 4180 CSV 读取（状态机，参考 DBeaver DataImporterCSV）：限定符里的分隔符、换行照常保留，"" 转义为一个引号；
/// 限定符出现在无引号字段中间时按普通字符处理（宽松模式）。行尾支持 \r\n、\n、\r。
/// </summary>
public sealed class CsvRecordSource(string path, CsvOptions options) : IRecordSource
{
    public IReadOnlyList<string> Sheets { get; } = [Path.GetFileNameWithoutExtension(path)];

    /// <summary>实际使用的编码（自动识别时读第一行之后才知道）。</summary>
    public string? DetectedEncoding { get; private set; }

    public IEnumerable<string?[]> ReadRows(string sheet)
    {
        using var reader = TextEncodings.OpenReader(path, options.Encoding);
        reader.Peek();
        DetectedEncoding = TextEncodings.DisplayName(reader.CurrentEncoding);
        foreach (var row in Parse(reader, options.Delimiter, options.Qualifier)) yield return row;
    }

    public static IEnumerable<string?[]> Parse(TextReader reader, char delimiter, char qualifier)
    {
        var row = new List<string?>();
        var field = new StringBuilder();
        var quoted = false;          // 当前在限定符里
        var wasQuoted = false;       // 当前字段曾被限定符包住（空的 "" 是空串，不是 NULL）
        var atFieldStart = true;
        var buf = new char[1 << 16];
        int n;
        var pendingCr = false;

        string? Take()
        {
            var v = field.Length == 0 && !wasQuoted ? null : field.ToString();
            field.Clear();
            wasQuoted = false;
            atFieldStart = true;
            return v;
        }

        while ((n = reader.Read(buf, 0, buf.Length)) > 0)
        {
            for (var i = 0; i < n; i++)
            {
                var c = buf[i];
                if (pendingCr)
                {
                    pendingCr = false;
                    if (c == '\n') continue;
                }
                if (quoted)
                {
                    if (c == qualifier)
                    {
                        // 看下一个字符：同样是限定符就是转义；可能跨缓冲区，交给下一轮用 lookahead 标记处理
                        if (i + 1 < n)
                        {
                            if (buf[i + 1] == qualifier) { field.Append(qualifier); i++; continue; }
                            quoted = false;
                            continue;
                        }
                        var next = reader.Peek();
                        if (next == qualifier) { field.Append(qualifier); reader.Read(); continue; }
                        quoted = false;
                        continue;
                    }
                    field.Append(c);
                    continue;
                }
                if (atFieldStart && c == qualifier && qualifier != '\0')
                {
                    quoted = true;
                    wasQuoted = true;
                    atFieldStart = false;
                    continue;
                }
                if (c == delimiter)
                {
                    row.Add(Take());
                    continue;
                }
                if (c is '\n' or '\r')
                {
                    row.Add(Take());
                    // 整行空白（只有一个空字段）跳过
                    if (!(row.Count == 1 && row[0] is null)) yield return row.ToArray();
                    row.Clear();
                    pendingCr = c == '\r';
                    continue;
                }
                atFieldStart = false;
                field.Append(c);
            }
        }
        if (field.Length > 0 || wasQuoted || row.Count > 0)
        {
            row.Add(Take());
            if (!(row.Count == 1 && row[0] is null)) yield return row.ToArray();
        }
    }

    public void Dispose() { }
}

/// <summary>
/// xlsx 流式读取，不依赖第三方库（规则对照 ExcelDataReader）：
/// 按 rels 找工作表、共享字符串表整体载入、样式里判断日期格式，单元格按 r 属性定位列，缺失的单元格补 null。
/// 数字保留原始文本（避免 0.1+0.2 这类二进制浮点误差），日期格式的数字转成 yyyy-MM-dd HH:mm:ss。
/// </summary>
public sealed class XlsxRecordSource : IRecordSource
{
    private readonly ZipArchive _zip;
    private readonly Dictionary<string, string> _sheetPaths = new();
    private List<string>? _shared;
    private HashSet<int>? _dateStyles;
    private bool _date1904;

    public XlsxRecordSource(string path)
    {
        _zip = ZipFile.OpenRead(path);
        var workbookPath = "xl/workbook.xml";
        var rootRels = Rels("_rels/.rels", "");
        var office = rootRels.Values.FirstOrDefault(v => v.EndsWith("workbook.xml", StringComparison.OrdinalIgnoreCase));
        if (office is not null) workbookPath = office.TrimStart('/');
        var dir = Path.GetDirectoryName(workbookPath)?.Replace('\\', '/') ?? "xl";
        var rels = Rels($"{dir}/_rels/{Path.GetFileName(workbookPath)}.rels", dir);

        var names = new List<string>();
        using (var x = Xml(workbookPath))
        {
            while (x is not null && x.Read())
            {
                if (x.NodeType != XmlNodeType.Element) continue;
                if (x.LocalName == "workbookPr" && x.GetAttribute("date1904") is "1" or "true") _date1904 = true;
                if (x.LocalName != "sheet") continue;
                var name = x.GetAttribute("name") ?? $"Sheet{names.Count + 1}";
                var rid = x.GetAttribute("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships")
                          ?? x.GetAttribute("r:id");
                if (rid is not null && rels.TryGetValue(rid, out var target)) { names.Add(name); _sheetPaths[name] = target; }
            }
        }
        Sheets = names;
        _sharedPath = rels.Values.FirstOrDefault(v => v.EndsWith("sharedStrings.xml", StringComparison.OrdinalIgnoreCase));
        _stylesPath = rels.Values.FirstOrDefault(v => v.EndsWith("styles.xml", StringComparison.OrdinalIgnoreCase));
    }

    private readonly string? _sharedPath;
    private readonly string? _stylesPath;

    public IReadOnlyList<string> Sheets { get; }

    private XmlReader? Xml(string entry)
    {
        var e = _zip.GetEntry(entry) ?? _zip.Entries.FirstOrDefault(z => string.Equals(z.FullName, entry, StringComparison.OrdinalIgnoreCase));
        return e is null ? null : XmlReader.Create(e.Open(), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = false });
    }

    /// <summary>读 .rels：Id → 规范化后的包内路径。</summary>
    private Dictionary<string, string> Rels(string entry, string baseDir)
    {
        var map = new Dictionary<string, string>();
        using var x = Xml(entry);
        while (x is not null && x.Read())
        {
            if (x.NodeType != XmlNodeType.Element || x.LocalName != "Relationship") continue;
            var id = x.GetAttribute("Id");
            var target = x.GetAttribute("Target");
            if (id is null || target is null) continue;
            var full = target.StartsWith('/') ? target.TrimStart('/') : NormalizePath(baseDir.Length == 0 ? target : $"{baseDir}/{target}");
            map[id] = full;
        }
        return map;
    }

    private static string NormalizePath(string path)
    {
        var parts = new List<string>();
        foreach (var p in path.Replace('\\', '/').Split('/'))
        {
            if (p is "" or ".") continue;
            if (p == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(p);
        }
        return string.Join('/', parts);
    }

    private void LoadShared()
    {
        if (_shared is not null) return;
        _shared = new List<string>();
        if (_sharedPath is null) return;
        using var x = Xml(_sharedPath);
        if (x is null) return;
        var sb = new StringBuilder();
        var depthPhonetic = 0;
        // 注意：ReadElementContentAsString 之后读取器已经停在下一个节点上，不能再 Read()，否则会跳过 </si>
        x.Read();
        while (!x.EOF)
        {
            if (x.NodeType == XmlNodeType.Element && x.LocalName == "t" && depthPhonetic == 0)
            {
                sb.Append(x.ReadElementContentAsString());
                continue;
            }
            if (x.NodeType == XmlNodeType.Element)
            {
                if (x.LocalName == "si") sb.Clear();
                else if (x.LocalName == "rPh" && !x.IsEmptyElement) depthPhonetic++;
            }
            else if (x.NodeType == XmlNodeType.EndElement)
            {
                if (x.LocalName == "si") _shared.Add(sb.ToString());
                else if (x.LocalName == "rPh") depthPhonetic--;
            }
            x.Read();
        }
    }

    private void LoadStyles()
    {
        if (_dateStyles is not null) return;
        _dateStyles = new HashSet<int>();
        if (_stylesPath is null) return;
        using var x = Xml(_stylesPath);
        if (x is null) return;
        var customFormats = new Dictionary<int, string>();
        var inCellXfs = false;
        var index = 0;
        while (x.Read())
        {
            if (x.NodeType == XmlNodeType.Element)
            {
                if (x.LocalName == "numFmt" && int.TryParse(x.GetAttribute("numFmtId"), out var id))
                    customFormats[id] = x.GetAttribute("formatCode") ?? "";
                else if (x.LocalName == "cellXfs") inCellXfs = !x.IsEmptyElement;
                else if (x.LocalName == "xf" && inCellXfs)
                {
                    if (int.TryParse(x.GetAttribute("numFmtId"), out var fmt) &&
                        (IsBuiltinDate(fmt) || customFormats.TryGetValue(fmt, out var code) && IsDateFormat(code)))
                        _dateStyles.Add(index);
                    index++;
                }
            }
            else if (x.NodeType == XmlNodeType.EndElement && x.LocalName == "cellXfs") inCellXfs = false;
        }
    }

    private static bool IsBuiltinDate(int id) => id is >= 14 and <= 22 or >= 27 and <= 36 or 45 or 46 or 47 or >= 50 and <= 58;

    /// <summary>自定义格式是否是日期：去掉引号文本、转义字符、[Red] 之类的方括号段后看有没有 y m d h s。</summary>
    public static bool IsDateFormat(string code)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < code.Length; i++)
        {
            var c = code[i];
            if (c == '"') { var end = code.IndexOf('"', i + 1); i = end < 0 ? code.Length : end; continue; }
            if (c == '\\') { i++; continue; }
            if (c == '[')
            {
                var end = code.IndexOf(']', i + 1);
                var inner = end < 0 ? "" : code[(i + 1)..end];
                if (inner is "h" or "hh" or "m" or "mm" or "s" or "ss") sb.Append(inner);
                i = end < 0 ? code.Length : end;
                continue;
            }
            sb.Append(c);
        }
        var s = sb.ToString().ToLowerInvariant();
        return s.IndexOfAny(['y', 'd', 'h', 's']) >= 0 || s.Contains('m') && !s.Contains("0");
    }

    public IEnumerable<string?[]> ReadRows(string sheet)
    {
        if (!_sheetPaths.TryGetValue(sheet, out var path)) yield break;
        LoadShared();
        LoadStyles();
        using var x = Xml(path);
        if (x is null) yield break;

        var expectedRow = 1;
        var cells = new List<string?>();
        var inRow = false;
        var col = 0;
        string? type = null;
        var style = 0;
        string? raw = null;
        StringBuilder? inline = null;

        // 同样的注意事项：ReadElementContentAsString 之后不能再 Read()
        x.Read();
        while (!x.EOF)
        {
            if (x.NodeType == XmlNodeType.Element)
            {
                switch (x.LocalName)
                {
                    case "row":
                    {
                        var rowNumber = int.TryParse(x.GetAttribute("r"), out var r) ? r : expectedRow;
                        // 中间空行（没有 <row>）补成空行，保持行号和 Excel 一致
                        while (expectedRow < rowNumber) { yield return Array.Empty<string?>(); expectedRow++; }
                        expectedRow = rowNumber + 1;
                        cells.Clear();
                        if (x.IsEmptyElement) yield return Array.Empty<string?>();
                        else inRow = true;
                        break;
                    }
                    case "c" when inRow:
                        col = ColumnIndex(x.GetAttribute("r"), cells.Count);
                        type = x.GetAttribute("t");
                        style = int.TryParse(x.GetAttribute("s"), out var st) ? st : 0;
                        raw = null;
                        inline = null;
                        if (x.IsEmptyElement)
                        {
                            while (cells.Count < col) cells.Add(null);
                            cells.Add(null);
                        }
                        break;
                    case "v" when inRow:
                        raw = x.ReadElementContentAsString();
                        continue;
                    case "t" when inRow && type == "inlineStr":
                        (inline ??= new StringBuilder()).Append(x.ReadElementContentAsString());
                        continue;
                }
            }
            else if (x.NodeType == XmlNodeType.EndElement && inRow)
            {
                if (x.LocalName == "c")
                {
                    while (cells.Count < col) cells.Add(null);
                    cells.Add(ConvertCell(type == "inlineStr" ? inline?.ToString() : raw, type, style));
                }
                else if (x.LocalName == "row")
                {
                    inRow = false;
                    yield return cells.ToArray();
                }
            }
            x.Read();
        }
    }

    private string? ConvertCell(string? raw, string? type, int style)
    {
        if (raw is null) return null;
        switch (type)
        {
            case "s":
                return int.TryParse(raw, out var idx) && _shared is not null && idx >= 0 && idx < _shared.Count ? _shared[idx] : null;
            case "b":
                return raw == "1" ? "1" : "0";
            case "e":
                return null;
            case "str" or "inlineStr" or "d":
                return raw;
        }
        if (_dateStyles!.Contains(style) && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var oa))
        {
            try
            {
                var dt = DateTime.FromOADate(oa);
                if (_date1904) dt = dt.AddDays(1462);
                return dt.TimeOfDay == TimeSpan.Zero ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : dt.Date == new DateTime(1899, 12, 30) ? dt.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                    : dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            }
            catch (ArgumentException) { return raw; }
        }
        // 科学计数法的数字转成普通写法
        if (raw.Contains('E') && decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var dec))
            return dec.ToString(CultureInfo.InvariantCulture);
        return raw;
    }

    /// <summary>"BC12" → 54（从 0 开始）；没有 r 属性时用上一格 + 1。</summary>
    private static int ColumnIndex(string? reference, int fallback)
    {
        if (string.IsNullOrEmpty(reference)) return fallback;
        var col = 0;
        foreach (var ch in reference)
        {
            if (ch is >= 'A' and <= 'Z') col = col * 26 + (ch - 'A' + 1);
            else if (ch is >= 'a' and <= 'z') col = col * 26 + (ch - 'a' + 1);
            else break;
        }
        return col == 0 ? fallback : col - 1;
    }

    public void Dispose() => _zip.Dispose();
}
