using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;
using Oarloom.Core.Abstractions;

namespace Oarloom.Core.Export;

/// <summary>导出格式，对应导出向导第一步的选项。</summary>
public enum ExportFormat { Csv, Txt, Json, Excel, Sql }

public static class ExportFormats
{
    public static string DisplayName(this ExportFormat f) => f switch
    {
        ExportFormat.Csv => "CSV 文件 (*.csv)",
        ExportFormat.Txt => "文本文件 (*.txt)",
        ExportFormat.Json => "JSON 文件 (*.json)",
        ExportFormat.Excel => "Excel 文件 (*.xlsx)",
        ExportFormat.Sql => "SQL 脚本文件 (*.sql)",
        _ => f.ToString()
    };

    public static string Extension(this ExportFormat f) => f switch
    {
        ExportFormat.Csv => ".csv",
        ExportFormat.Txt => ".txt",
        ExportFormat.Json => ".json",
        ExportFormat.Excel => ".xlsx",
        _ => ".sql"
    };
}

public sealed class ExportOptions
{
    /// <summary>第一行写字段名（CSV / TXT / Excel）。</summary>
    public bool IncludeHeader { get; set; } = true;
    /// <summary>CSV 的字段分隔符；TXT 固定用制表符。</summary>
    public string Delimiter { get; set; } = ",";
    /// <summary>写 UTF-8 BOM，Excel 双击打开 CSV 时中文才不乱码。</summary>
    public bool Utf8Bom { get; set; } = true;
    public string NullText { get; set; } = "";
    /// <summary>SQL 格式：每多少行一条 INSERT，1 表示逐行。</summary>
    public int RowsPerInsert { get; set; } = 100;
}

/// <summary>流式写出：一次只处理一行，内存占用和表大小无关。</summary>
public interface IExportWriter : IAsyncDisposable
{
    Task BeginAsync(IReadOnlyList<ResultColumn> columns);
    Task WriteRowAsync(object?[] row);
    Task EndAsync();
}

internal static class ValueText
{
    public static string Format(object? v, string nullText) => v switch
    {
        null or DBNull => nullText,
        DateTime dt => dt.ToString(dt.Ticks % TimeSpan.TicksPerSecond == 0
            ? (dt.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss")
            : "yyyy-MM-dd HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFzzz", CultureInfo.InvariantCulture),
        bool b => b ? "1" : "0",
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? ""
    };
}

/// <summary>CSV / TXT。字段含分隔符、引号或换行时加双引号并转义，符合 RFC 4180。</summary>
public sealed class DelimitedWriter(Stream stream, ExportOptions options, string delimiter) : IExportWriter
{
    private readonly StreamWriter _w = new(stream, new UTF8Encoding(options.Utf8Bom), 1 << 16) { NewLine = "\r\n" };

    public async Task BeginAsync(IReadOnlyList<ResultColumn> columns)
    {
        if (options.IncludeHeader)
            await _w.WriteLineAsync(string.Join(delimiter, columns.Select(c => Escape(c.Name))));
    }

    public Task WriteRowAsync(object?[] row) =>
        _w.WriteLineAsync(string.Join(delimiter, row.Select(v => Escape(ValueText.Format(v, options.NullText)))));

    public Task EndAsync() => _w.FlushAsync();

    private string Escape(string s) =>
        s.Contains(delimiter) || s.Contains('"') || s.Contains('\n') || s.Contains('\r')
            ? "\"" + s.Replace("\"", "\"\"") + "\""
            : s;

    public ValueTask DisposeAsync() => _w.DisposeAsync();
}

/// <summary>JSON：对象数组，数值和布尔保持原类型，其余写字符串。</summary>
public sealed class JsonExportWriter(Stream stream) : IExportWriter
{
    private readonly Utf8JsonWriter _w = new(stream, new JsonWriterOptions
    {
        Indented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
    private IReadOnlyList<ResultColumn> _columns = Array.Empty<ResultColumn>();

    public Task BeginAsync(IReadOnlyList<ResultColumn> columns)
    {
        _columns = columns;
        _w.WriteStartArray();
        return Task.CompletedTask;
    }

    public async Task WriteRowAsync(object?[] row)
    {
        _w.WriteStartObject();
        for (var i = 0; i < row.Length; i++)
        {
            _w.WritePropertyName(_columns[i].Name);
            switch (row[i])
            {
                case null or DBNull: _w.WriteNullValue(); break;
                case bool b: _w.WriteBooleanValue(b); break;
                case int or long or short or byte or sbyte or uint or ulong or ushort:
                    _w.WriteNumberValue(Convert.ToDecimal(row[i], CultureInfo.InvariantCulture)); break;
                case decimal d: _w.WriteNumberValue(d); break;
                case double db when double.IsFinite(db): _w.WriteNumberValue(db); break;
                case float f when float.IsFinite(f): _w.WriteNumberValue(f); break;
                default: _w.WriteStringValue(ValueText.Format(row[i], "")); break;
            }
        }
        _w.WriteEndObject();
        // 攒够一段就落盘，避免大表把整个 JSON 憋在缓冲区里
        if (_w.BytesPending > 1 << 16) await _w.FlushAsync();
    }

    public async Task EndAsync()
    {
        _w.WriteEndArray();
        await _w.FlushAsync();
    }

    public ValueTask DisposeAsync() => _w.DisposeAsync();
}

/// <summary>
/// Excel xlsx。自己按 OpenXML 最小结构写 zip，不引第三方库（体积和内存都省）；
/// 工作表 XML 直接流式写进 zip 条目，百万行也不会整表进内存。
/// </summary>
public sealed class XlsxWriter(Stream stream, ExportOptions options, string sheetName) : IExportWriter
{
    private ZipArchive? _zip;
    private Stream? _sheetStream;
    private XmlWriter? _x;
    private int _rowIndex;

    public async Task BeginAsync(IReadOnlyList<ResultColumn> columns)
    {
        _zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        await Part("[Content_Types].xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
              <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
            </Types>
            """);
        await Part("_rels/.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
            </Relationships>
            """);
        var safeName = new string(sheetName.Where(ch => !"[]:*?/\\".Contains(ch)).Take(31).ToArray());
        await Part("xl/workbook.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
              <sheets><sheet name="{System.Security.SecurityElement.Escape(string.IsNullOrEmpty(safeName) ? "Sheet1" : safeName)}" sheetId="1" r:id="rId1"/></sheets>
            </workbook>
            """);
        await Part("xl/_rels/workbook.xml.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
            </Relationships>
            """);

        _sheetStream = _zip.CreateEntry("xl/worksheets/sheet1.xml", CompressionLevel.Fastest).Open();
        _x = XmlWriter.Create(_sheetStream, new XmlWriterSettings { Async = true, Encoding = new UTF8Encoding(false) });
        await _x.WriteStartDocumentAsync(true);
        _x.WriteStartElement("worksheet", "http://schemas.openxmlformats.org/spreadsheetml/2006/main");
        _x.WriteStartElement("sheetData");
        if (options.IncludeHeader) await WriteRowAsync(columns.Select(c => (object?)c.Name).ToArray());
    }

    public async Task WriteRowAsync(object?[] row)
    {
        var x = _x!;
        _rowIndex++;
        x.WriteStartElement("row");
        x.WriteAttributeString("r", _rowIndex.ToString(CultureInfo.InvariantCulture));
        for (var i = 0; i < row.Length; i++)
        {
            var v = row[i];
            if (v is null or DBNull) continue;
            x.WriteStartElement("c");
            x.WriteAttributeString("r", CellRef(i, _rowIndex));
            if (IsExcelNumber(v))
            {
                x.WriteElementString("v", Convert.ToString(v, CultureInfo.InvariantCulture));
            }
            else
            {
                x.WriteAttributeString("t", "inlineStr");
                x.WriteStartElement("is");
                x.WriteStartElement("t");
                x.WriteAttributeString("xml", "space", null, "preserve");
                x.WriteString(StripInvalidXml(ValueText.Format(v, "")));
                x.WriteEndElement();
                x.WriteEndElement();
            }
            x.WriteEndElement();
        }
        x.WriteEndElement();
        if (_rowIndex % 1000 == 0) await x.FlushAsync();
    }

    public async Task EndAsync()
    {
        _x!.WriteEndElement();
        _x.WriteEndElement();
        await _x.WriteEndDocumentAsync();
        await _x.FlushAsync();
    }

    /// <summary>
    /// Excel 用双精度存数字，超过 15 位有效数字会被改掉（长订单号、雪花 id 最常见），这类值按文本写。
    /// </summary>
    private static bool IsExcelNumber(object v) => v switch
    {
        int or short or byte or sbyte or uint or ushort => true,
        long l => Math.Abs(l) < 1_000_000_000_000_000L,
        decimal m => Math.Abs(m) < 1_000_000_000_000_000m && m == Math.Round(m, 6),
        double d => double.IsFinite(d),
        float f => float.IsFinite(f),
        _ => false
    };

    private async Task Part(string name, string content)
    {
        await using var s = _zip!.CreateEntry(name, CompressionLevel.Fastest).Open();
        var bytes = Encoding.UTF8.GetBytes(content.Trim());
        await s.WriteAsync(bytes);
    }

    private static string CellRef(int col, int row)
    {
        var name = "";
        for (var n = col + 1; n > 0; n = (n - 1) / 26) name = (char)('A' + (n - 1) % 26) + name;
        return name + row.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>XML 1.0 不允许的控制字符（数据库里偶尔会有）会让 Excel 打不开文件，写之前剔掉。</summary>
    private static string StripInvalidXml(string s) =>
        s.Any(ch => !XmlConvert.IsXmlChar(ch)) ? new string(s.Where(XmlConvert.IsXmlChar).ToArray()) : s;

    public async ValueTask DisposeAsync()
    {
        if (_x is not null) await _x.DisposeAsync();
        if (_sheetStream is not null) await _sheetStream.DisposeAsync();
        _zip?.Dispose();
    }
}

/// <summary>SQL INSERT 语句。多行合并成一条 INSERT，回灌速度快得多。</summary>
public sealed class SqlInsertWriter(TextWriter writer, bool ownsWriter, ExportOptions options, IDbDriver driver, string? schema, string table) : IExportWriter
{
    private readonly TextWriter _w = writer;
    private readonly List<string> _pending = new();
    private string _head = "";

    public Task BeginAsync(IReadOnlyList<ResultColumn> columns)
    {
        _head = $"INSERT INTO {driver.QualifiedName(schema, table)} ({string.Join(", ", columns.Select(c => driver.QuoteIdentifier(c.Name)))}) VALUES";
        return Task.CompletedTask;
    }

    public async Task WriteRowAsync(object?[] row)
    {
        _pending.Add("(" + string.Join(", ", row.Select(driver.FormatLiteral)) + ")");
        if (_pending.Count >= Math.Max(1, options.RowsPerInsert)) await FlushPendingAsync();
    }

    public async Task EndAsync()
    {
        await FlushPendingAsync();
        await _w.FlushAsync();
    }

    private async Task FlushPendingAsync()
    {
        if (_pending.Count == 0) return;
        await _w.WriteLineAsync(_head);
        await _w.WriteLineAsync(string.Join(",\n", _pending) + ";");
        _pending.Clear();
    }

    public ValueTask DisposeAsync() => ownsWriter ? _w.DisposeAsync() : ValueTask.CompletedTask;
}
