using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using Logistics.Application.TransportRequests;

namespace Logistics.Infrastructure.TransportRequests;

// Inspect bounded ZIP/XML before ClosedXML allocates its object graph. Never extract files to disk.
internal static class ExcelPackageGuard
{
    public const int MaximumFileBytes = 5 * 1024 * 1024;
    private const long MaximumExpandedBytes = 25 * 1024 * 1024;
    private static readonly XNamespace Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    public static Dictionary<string, Dictionary<string, string>> Inspect(Stream file, CancellationToken token)
    {
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count is 0 or > 128) throw Invalid("Gói XLSX có số entry không được hỗ trợ.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var xml = new Dictionary<string, XDocument>(StringComparer.Ordinal);
        long expanded = 0;
        var cells = 0;
        var nodes = 0;
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (!names.Add(entry.FullName) || entry.FullName.Contains("..", StringComparison.Ordinal)
                || entry.FullName.Contains('\\') || entry.FullName.StartsWith('/'))
                throw Invalid("Đường dẫn hoặc entry XLSX không hợp lệ.");
            expanded = checked(expanded + entry.Length);
            if (entry.Length > 10 * 1024 * 1024 || expanded > MaximumExpandedBytes)
                throw Invalid("Gói XLSX vượt giới hạn giải nén 25 MiB hoặc 10 MiB/entry.");
            if (entry.FullName.EndsWith('/')) continue;
            if (!(entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                  || entry.FullName.EndsWith(".psmdcp", StringComparison.OrdinalIgnoreCase)
                  || entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)))
                throw Invalid("Chỉ hỗ trợ XLSX dữ liệu, không chứa ảnh, macro hoặc tệp nhúng.");
            using var stream = entry.Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = 10 * 1024 * 1024, IgnoreWhitespace = true
            });
            // Bounded streaming pass, before building any XML tree.
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (++nodes > 200000 || reader.Depth > 64) throw Invalid("XLSX có cấu trúc quá phức tạp.");
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.LocalName == "c" && ++cells > 30000) throw Invalid("XLSX vượt giới hạn 30000 ô.");
                if (reader.LocalName == "Relationship" && reader.GetAttribute("TargetMode") == "External")
                    throw Invalid("Không hỗ trợ liên kết ngoài trong XLSX.");
            }
            using var second = entry.Open();
            using var safeReader = XmlReader.Create(second, new XmlReaderSettings
            { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 10 * 1024 * 1024 });
            xml.Add(entry.FullName, XDocument.Load(safeReader));
        }
        if (!xml.TryGetValue("[Content_Types].xml", out var types)) throw Invalid("Thiếu mô tả kiểu gói XLSX.");
        var mainType = (string?)types.Descendants().SingleOrDefault(e => (string?)e.Attribute("PartName") == "/xl/workbook.xml")?.Attribute("ContentType")
            ?? (string?)types.Descendants().SingleOrDefault(e => e.Name.LocalName == "Default" && (string?)e.Attribute("Extension") == "xml")?.Attribute("ContentType");
        if (mainType != "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"
            || !xml.TryGetValue("xl/workbook.xml", out var workbook)
            || !xml.TryGetValue("xl/_rels/workbook.xml.rels", out var rels))
            throw Invalid("File không phải mẫu XLSX được hỗ trợ (không hỗ trợ mật khẩu hoặc macro).");
        if (workbook.Descendants(Spreadsheet + "sheet").Count() > 8)
            throw Invalid("XLSX có quá nhiều sheet.");
        if (xml.TryGetValue("xl/styles.xml", out var styles) && styles.Descendants().Count() > 12000)
            throw Invalid("XLSX có quá nhiều định dạng ô.");
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in workbook.Descendants(Spreadsheet + "sheet"))
        {
            token.ThrowIfCancellationRequested();
            var id = (string?)sheet.Attribute(XName.Get("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships"));
            var target = (string?)rels.Descendants().SingleOrDefault(e => (string?)e.Attribute("Id") == id)?.Attribute("Target");
            if (target is null) throw Invalid("Liên kết sheet không hợp lệ.");
            var path = target.StartsWith('/') ? target[1..] : "xl/" + target;
            if (!xml.TryGetValue(path, out var data)) throw Invalid("Không tìm thấy dữ liệu sheet.");
            var numbers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cell in data.Descendants(Spreadsheet + "c"))
            {
                var address = (string?)cell.Attribute("r");
                if (address is null || address.Length > 10) throw Invalid("Địa chỉ ô không hợp lệ.");
                if (cell.Attribute("t") is null || (string?)cell.Attribute("t") == "n")
                    if (cell.Element(Spreadsheet + "v") is { } value)
                        numbers.Add(address, value.Value);
            }
            if (!result.TryAdd(ExcelTemplateV1.Normalize((string?)sheet.Attribute("name") ?? ""), numbers))
                throw Invalid("Tên sheet trùng sau chuẩn hóa Unicode.");
        }
        file.Position = 0;
        return result;
    }

    internal static ExcelImportFileException Invalid(string message) => new("InvalidExcelFile", message);
}
