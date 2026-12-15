using System.Globalization;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Infrastructure.TransportRequests;

public sealed class TransportRequestExcelParser(TimeProvider clock)
{
    public async Task<TransportRequestImportResult> ParseAsync(Stream file, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var buffer = new MemoryStream();
        var block = new byte[81920];
        int read;
        while ((read = await file.ReadAsync(block, token)) != 0)
        {
            if (buffer.Length + read > ExcelPackageGuard.MaximumFileBytes)
                throw new ExcelImportFileException("ExcelFileTooLarge", "File Excel tối đa 5 MiB.", true);
            buffer.Write(block, 0, read);
        }
        if (buffer.Length == 0) throw ExcelPackageGuard.Invalid("File Excel trống.");
        buffer.Position = 0;
        try
        {
            var numbers = ExcelPackageGuard.Inspect(buffer, token);
            token.ThrowIfCancellationRequested();
            using var workbook = new XLWorkbook(buffer);
            token.ThrowIfCancellationRequested();
            return Parse(workbook, numbers, token);
        }
        catch (OperationCanceledException) { throw; }
        catch (ExcelImportFileException) { throw; }
        catch (Exception e) when (e is InvalidDataException or IOException or System.Xml.XmlException
            or ArgumentException or InvalidOperationException or FormatException or OverflowException
            or NotSupportedException or KeyNotFoundException or DocumentFormat.OpenXml.Packaging.OpenXmlPackageException)
        {
            throw ExcelPackageGuard.Invalid("Không đọc được XLSX. Kiểm tra file hỏng, mật khẩu hoặc cấu trúc không được hỗ trợ.");
        }
    }

    private TransportRequestImportResult Parse(XLWorkbook workbook,
        Dictionary<string, Dictionary<string, string>> numbers, CancellationToken token)
    {
        var result = new TransportRequestImportResult();
        var request = Table(workbook, ExcelTemplateV1.RequestSheet, ExcelTemplateV1.RequestColumns.Take(2), 1, token);
        var stops = Table(workbook, ExcelTemplateV1.StopsSheet, ExcelTemplateV1.StopColumns.Take(6), 100, token);
        var lots = Table(workbook, ExcelTemplateV1.LotsSheet,
            ExcelTemplateV1.LotColumns.Where(c => c is not ("Tổng thể tích (m³)" or "Giá trị khai báo" or "Lưu ý xử lý")), 1000, token);
        if (request.Rows.Count != 1) throw ExcelPackageGuard.Invalid("Sheet Yêu cầu phải có đúng một dòng dữ liệu.");

        CellReader Reader(SheetTable table, int row, string prefix, Dictionary<string, string> raw)
            => new(table, row, prefix, raw, result.Issues, numbers[ExcelTemplateV1.Normalize(table.Sheet.Name)], token);

        result.RequestRow = request.Rows[0];
        var header = Reader(request, result.RequestRow, "", result.RawValues);
        var version = header.Number("Phiên bản mẫu", "TemplateVersion", true, 0, 1, int.MaxValue);
        if (version.HasValue && version != 1) throw new ExcelImportFileException("UnsupportedExcelTemplate", "Chỉ hỗ trợ Phiên bản mẫu = 1.");
        result.TemplateVersion = version.HasValue ? (int)version.Value : null;
        result.CustomerCode = header.Text("Mã khách hàng", "CustomerCode", true);
        result.RequestedPickupAt = header.Date("Thời gian lấy dự kiến", "RequestedPickupAt");
        result.RequestedDeliveryAt = header.Date("Thời gian giao dự kiến", "RequestedDeliveryAt");
        var sourceCells = new Dictionary<string, (CellReader Reader, string Column)>();
        void Map(CellReader reader, string column, string path) => sourceCells[path] = (reader, column);
        Map(header, "Thời gian lấy dự kiến", "RequestedPickupAt");
        Map(header, "Thời gian giao dự kiến", "RequestedDeliveryAt");

        foreach (var row in stops.Rows)
        {
            token.ThrowIfCancellationRequested();
            var stop = new ImportedRequestStop { Row = row };
            var index = result.Stops.Count;
            var prefix = $"Stops[{index}].";
            var r = Reader(stops, row, prefix, stop.RawValues);
            stop.Code = r.Text("Mã điểm", "Code", true);
            var type = r.Text("Loại điểm", "StopType", true);
            stop.StopType = string.Equals(type?.Normalize(), "Lấy", StringComparison.OrdinalIgnoreCase) ? "PICKUP"
                : string.Equals(type?.Normalize(), "Giao", StringComparison.OrdinalIgnoreCase) ? "DELIVERY" : null;
            if (type is not null && stop.StopType is null) r.Error("InvalidStopType", "Loại điểm", "StopType", "chỉ nhận Lấy hoặc Giao.");
            var sequence = r.Number("Thứ tự", "SequenceNumber", true, 0, 1, int.MaxValue);
            stop.SequenceNumber = sequence.HasValue ? (int)sequence.Value : null;
            var handling = r.Text("Bên bốc/dỡ", "HandlingProvider");
            stop.HandlingProvider = handling switch { "Khách tự bố trí" or "CUSTOMER" => "CUSTOMER", "Thuê công ty" or "COMPANY" => "COMPANY", _ => null };
            if (handling is not null && stop.HandlingProvider is null) r.Error("InvalidHandlingProvider", "Bên bốc/dỡ", "HandlingProvider", "chỉ nhận Khách tự bố trí hoặc Thuê công ty.");
            stop.ContactName = r.Text("Người liên hệ", "ContactName", true);
            stop.ContactPhone = r.Text("Số điện thoại", "ContactPhone", true, textOnly: true);
            stop.Address = r.Text("Địa chỉ", "Address", true);
            stop.Note = r.Text("Ghi chú", "Note");
            result.Stops.Add(stop);
            foreach (var (column, field) in new[] { ("Loại điểm", "StopType"), ("Thứ tự", "SequenceNumber"),
                ("Bên bốc/dỡ", "HandlingProvider"), ("Người liên hệ", "ContactName"), ("Số điện thoại", "ContactPhone"), ("Địa chỉ", "Address"),
                ("Bắt đầu khung giờ", "WindowStartAt"), ("Kết thúc khung giờ", "WindowEndAt"), ("Ghi chú", "Note") })
                Map(r, column, prefix + field);
            CheckCode(r, stop.Code, "Mã điểm");
        }

        foreach (var row in lots.Rows)
        {
            token.ThrowIfCancellationRequested();
            var lot = new ImportedCargoLot { Row = row };
            var prefix = $"CargoLots[{result.CargoLots.Count}].";
            var r = Reader(lots, row, prefix, lot.RawValues);
            lot.Code = r.Text("Mã lô", "Code", true);
            lot.CargoName = r.Text("Tên hàng", "CargoName", true);
            lot.Unit = r.Text("Đơn vị", "Unit", true);
            lot.Quantity = r.Number("Số lượng", "Quantity", true, 3, 0.001m, 99999999999.999m);
            lot.WeightKg = r.Number("Tổng khối lượng (kg)", "WeightKg", true, 3, 0.001m, 99999999999.999m);
            lot.DeclaredValue = r.Number("Giá trị khai báo", "DeclaredValue", false, 2, 0, 9999999999999999.99m);
            lot.PickupStopCode = r.Text("Mã điểm lấy", "PickupStopKey", true);
            lot.DeliveryStopCode = r.Text("Mã điểm giao", "DeliveryStopKey", true);
            lot.HandlingNote = r.Text("Lưu ý xử lý", "HandlingNote");
            result.CargoLots.Add(lot);
            foreach (var (column, field) in new[] { ("Tên hàng", "CargoName"), ("Đơn vị", "Unit"),
                ("Số lượng", "Quantity"), ("Tổng khối lượng (kg)", "WeightKg"),
                ("Giá trị khai báo", "DeclaredValue"), ("Mã điểm lấy", "PickupStopKey"), ("Mã điểm giao", "DeliveryStopKey") })
                Map(r, column, prefix + field);
            CheckCode(r, lot.Code, "Mã lô");
        }

        void Duplicate(IEnumerable<(string? Code, int Row, string Path)> entries, string sheet, string column)
        {
            foreach (var group in entries.Where(x => x.Code is not null).GroupBy(x => x.Code!, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                foreach (var item in group) result.Issues.Add(new("DuplicateCode", "Error", $"Sheet {sheet}, dòng {item.Row}, cột {column}: mã bị trùng.", sheet, item.Row, column, item.Path));
        }
        Duplicate(result.Stops.Select((s, i) => (s.Code, s.Row, $"Stops[{i}].Code")), ExcelTemplateV1.StopsSheet, "Mã điểm");
        Duplicate(result.CargoLots.Select((s, i) => (s.Code, s.Row, $"CargoLots[{i}].Code")), ExcelTemplateV1.LotsSheet, "Mã lô");
        var byCode = result.Stops.Where(s => s.Code is not null).ToLookup(s => s.Code!, StringComparer.OrdinalIgnoreCase);
        Guid? Resolve(string? code, string type, string field, int index)
        {
            if (code is null) return null;
            var matches = byCode[code].ToArray();
            if (matches.Length == 1 && matches[0].StopType == type
                && Regex.IsMatch(code, @"\A[A-Za-z0-9_-]{1,30}\z")) return matches[0].ClientKey;
            var source = sourceCells[$"CargoLots[{index}].{field}"];
            source.Reader.Error("UnresolvedStop", source.Column, field, $"không tìm thấy duy nhất điểm {code} đúng loại {(type == "PICKUP" ? "Lấy" : "Giao")}.");
            return null;
        }
        for (var i = 0; i < result.CargoLots.Count; i++)
        {
            var lot = result.CargoLots[i];
            lot.PickupStopKey = Resolve(lot.PickupStopCode, "PICKUP", "PickupStopKey", i);
            lot.DeliveryStopKey = Resolve(lot.DeliveryStopCode, "DELIVERY", "DeliveryStopKey", i);
        }

        // Reuse the actual save/time constraints. Location and customer completion are intentionally deferred.
        var input = new CreateTransportRequestDraftRequest
        {
            SourceType = "Excel",
            RequestedPickupAt = result.RequestedPickupAt, RequestedDeliveryAt = result.RequestedDeliveryAt,
            Stops = result.Stops.Select(s => new RequestStopInput
            {
                ClientKey = s.ClientKey, StopType = s.StopType ?? "", SequenceNumber = s.SequenceNumber ?? 0,
                HandlingProvider = s.HandlingProvider, ContactName = s.ContactName ?? "", ContactPhone = s.ContactPhone ?? "", Address = s.Address ?? "",
                WindowStartAt = s.WindowStartAt, WindowEndAt = s.WindowEndAt, Note = s.Note
            }).ToList(),
            CargoLots = result.CargoLots.Select(l => new CargoLotInput
            {
                ClientKey = l.ClientKey, CargoName = l.CargoName ?? "", Unit = l.Unit ?? "",
                Quantity = l.Quantity, WeightKg = l.WeightKg, DeclaredValue = l.DeclaredValue,
                PickupStopKey = l.PickupStopKey ?? Guid.Empty, DeliveryStopKey = l.DeliveryStopKey ?? Guid.Empty
            }).ToList()
        };
        foreach (var (path, messages) in TransportRequestDraftValidator.Validate(input, clock))
        {
            if (path.EndsWith(".HandlingProvider", StringComparison.Ordinal))
            { foreach(var message in messages) General("MissingHandlingProvider", ExcelTemplateV1.StopsSheet, path, message, "Warning"); continue; }
            if (!sourceCells.TryGetValue(path, out var source)) continue;
            foreach (var message in messages) source.Reader.Error("Validation", source.Column, path.Split('.').Last(), message);
        }
        // An unresolved customer must stay null. Evaluate aggregate rules even when the
        // save DTO's required customer annotation short-circuits IValidatableObject.
        foreach (var validation in input.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(input)))
            foreach (var member in validation.MemberNames)
                if (sourceCells.TryGetValue(member, out var source))
                    source.Reader.Error("Validation", source.Column, member.Split('.').Last(), validation.ErrorMessage!);
        // DataAnnotations skips IValidatableObject when required coordinates are absent.
        // Evaluate the stop's coordinate-independent rules explicitly, without inventing coordinates.
        for (var i = 0; i < input.Stops.Count; i++)
            foreach (var validation in input.Stops[i].Validate(new System.ComponentModel.DataAnnotations.ValidationContext(input.Stops[i])))
                foreach (var member in validation.MemberNames)
                    if (sourceCells.TryGetValue($"Stops[{i}].{member}", out var source))
                        source.Reader.Error("Validation", source.Column, member, validation.ErrorMessage!);
        void General(string code, string sheet, string path, string message, string severity = "Error")
            => result.Issues.Add(new(code, severity, message, sheet, null, null, path));
        foreach (var group in result.Stops.Where(s => s.SequenceNumber.HasValue).GroupBy(s => s.SequenceNumber).Where(g => g.Count() > 1))
            foreach (var stop in group)
            {
                var source = sourceCells[$"Stops[{result.Stops.IndexOf(stop)}].SequenceNumber"];
                source.Reader.Error("DuplicateSequence", "Thứ tự", "SequenceNumber", "thứ tự bị trùng.");
            }
        if (!result.Stops.Any(s => s.StopType == "PICKUP")) General("MissingPickup", ExcelTemplateV1.StopsSheet, "Stops", "Cần ít nhất một điểm Lấy.");
        if (!result.Stops.Any(s => s.StopType == "DELIVERY")) General("MissingDelivery", ExcelTemplateV1.StopsSheet, "Stops", "Cần ít nhất một điểm Giao.");
        if (result.CargoLots.Count == 0) General("MissingCargo", ExcelTemplateV1.LotsSheet, "CargoLots", "Cần ít nhất một lô hàng.");
        try
        {
            if (result.CargoLots.Sum(l => l.WeightKg ?? 0) > 99999999999.999m)
                General("TotalOverflow", ExcelTemplateV1.LotsSheet, "TotalWeightKg", "Tổng khối lượng vượt numeric(14,3).");
        }
        catch (OverflowException) { General("TotalOverflow", ExcelTemplateV1.LotsSheet, "CargoLots", "Tổng số vượt giới hạn."); }
        General("MapConfirmationRequired", ExcelTemplateV1.StopsSheet, "Stops", "Admin cần chọn và xác nhận vị trí trên map trước khi lưu/gửi duyệt.", "Warning");
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static void CheckCode(CellReader reader, string? code, string column)
    {
        if (code is not null && !Regex.IsMatch(code, @"\A[A-Za-z0-9_-]{1,30}\z"))
            reader.Error("InvalidCode", column, "Code", "mã chỉ gồm chữ Latin không dấu, số, _ hoặc -, tối đa 30 ký tự.");
    }

    private sealed record SheetTable(IXLWorksheet Sheet, Dictionary<string, int> Columns, List<int> Rows);

    private static SheetTable Table(XLWorkbook book, string name, IEnumerable<string> required, int maximumRows, CancellationToken token)
    {
        var sheet = book.Worksheets.SingleOrDefault(s => string.Equals(ExcelTemplateV1.Normalize(s.Name), name, StringComparison.OrdinalIgnoreCase))
            ?? throw ExcelPackageGuard.Invalid($"Thiếu sheet {name}.");
        var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var cell in sheet.Row(1).CellsUsed(XLCellsUsedOptions.Contents))
        {
            token.ThrowIfCancellationRequested();
            if (cell.HasFormula || cell.DataType != XLDataType.Text) throw ExcelPackageGuard.Invalid($"Tiêu đề sheet {name} phải là Text.");
            if (!columns.TryAdd(ExcelTemplateV1.Normalize(cell.GetString()), cell.Address.ColumnNumber))
                throw ExcelPackageGuard.Invalid($"Sheet {name} có tiêu đề trùng sau chuẩn hóa.");
        }
        foreach (var column in required)
            if (!columns.ContainsKey(column)) throw ExcelPackageGuard.Invalid($"Sheet {name} thiếu cột {column}.");
        var rows = sheet.CellsUsed(XLCellsUsedOptions.Contents).Where(c => c.Address.RowNumber > 1
                && (c.HasFormula || c.DataType != XLDataType.Text || !string.IsNullOrWhiteSpace(c.GetString())))
            .Select(c => c.Address.RowNumber).Distinct().Order().ToList();
        if (rows.Count > maximumRows) throw ExcelPackageGuard.Invalid($"Sheet {name} tối đa {maximumRows} dòng dữ liệu.");
        var mappedColumns = columns.Values.ToHashSet();
        if (sheet.CellsUsed(XLCellsUsedOptions.Contents).Any(c => c.Address.RowNumber > 1 && !mappedColumns.Contains(c.Address.ColumnNumber)
                && (c.HasFormula || c.DataType != XLDataType.Text || !string.IsNullOrWhiteSpace(c.GetString()))))
            throw ExcelPackageGuard.Invalid($"Sheet {name} có dữ liệu ở cột không có tiêu đề.");
        foreach (var range in sheet.MergedRanges)
            if (range.RangeAddress.LastAddress.RowNumber >= 1)
                throw ExcelPackageGuard.Invalid($"Không hỗ trợ ô gộp trên sheet {name}.");
        return new(sheet, columns, rows);
    }

    private sealed class CellReader
    {
        private readonly SheetTable table;
        private readonly int row;
        private readonly string prefix;
        private readonly List<TransportRequestImportIssue> issues;
        private readonly Dictionary<string, string> numbers;
        private readonly CancellationToken token;

        public CellReader(SheetTable table, int row, string prefix, Dictionary<string, string> raw,
            List<TransportRequestImportIssue> issues, Dictionary<string, string> numbers, CancellationToken token)
        {
            this.table = table; this.row = row; this.prefix = prefix; this.issues = issues; this.numbers = numbers; this.token = token;
            var knownColumns = ExcelTemplateV1.Normalize(table.Sheet.Name).ToUpperInvariant() switch
            {
                "YÊU CẦU" => ExcelTemplateV1.RequestColumns,
                "ĐIỂM" => ExcelTemplateV1.CurrentStopColumns,
                _ => ExcelTemplateV1.LotColumns
            };
            foreach (var (header, col) in table.Columns)
            {
                // Old templates may contain any legacy volume value or formula. Ignore it
                // entirely: do not parse, validate, evaluate or map it into the proposal.
                if (string.Equals(header, "Tổng thể tích (m³)", StringComparison.OrdinalIgnoreCase)) continue;
                var cell = table.Sheet.Cell(row, col);
                raw[header] = cell.HasFormula ? "=" + cell.FormulaA1 : Raw(cell);
                if (!knownColumns.Contains(header, StringComparer.OrdinalIgnoreCase))
                {
                    issues.Add(new("IgnoredColumn", "Warning", $"Sheet {table.Sheet.Name}, dòng {row}, cột {header}: cột ngoài mẫu không được ánh xạ.",
                        table.Sheet.Name, row, header, prefix + "RawValues." + header));
                    if (cell.HasFormula) Error("FormulaNotAllowed", header, "RawValues." + header, "không nhận công thức.");
                }
            }
        }

        private string Raw(IXLCell cell) => numbers.TryGetValue(cell.Address.ToString()!, out var n) ? n
            : cell.DataType == XLDataType.DateTime ? cell.GetDateTime().ToString("O", CultureInfo.InvariantCulture)
            : cell.Value.ToString(CultureInfo.InvariantCulture);

        private IXLCell? Cell(string column, string field, bool required)
        {
            token.ThrowIfCancellationRequested();
            var cell = table.Columns.TryGetValue(column, out var col) ? table.Sheet.Cell(row, col) : null;
            if (cell?.HasFormula == true)
            { Error("FormulaNotAllowed", column, field, "không nhận công thức."); return null; }
            if (cell is null || cell.IsEmpty() || (cell.DataType == XLDataType.Text && string.IsNullOrWhiteSpace(cell.GetString())))
            { if (required) Error("Required", column, field, "bắt buộc nhập."); return null; }
            if (cell.DataType == XLDataType.Error)
            { Error("ExcelCellError", column, field, "ô chứa lỗi Excel."); return null; }
            return cell;
        }

        public string? Text(string column, string field, bool required = false, bool textOnly = false)
        {
            var cell = Cell(column, field, required);
            if (cell is null) return null;
            if (textOnly && cell.DataType != XLDataType.Text)
            { Error("TextRequired", column, field, "phải là Text để giữ số 0 đầu."); return null; }
            return Raw(cell).Trim();
        }

        public decimal? Number(string column, string field, bool required, int scale, decimal min, decimal max)
        {
            var cell = Cell(column, field, required);
            if (cell is null) return null;
            var raw = Raw(cell).Trim();
            var pattern = cell.DataType == XLDataType.Number ? @"\A[+-]?[0-9]+(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z" : @"\A[+-]?[0-9]+(?:\.[0-9]+)?\z";
            if (cell.DataType is not (XLDataType.Number or XLDataType.Text) || !Regex.IsMatch(raw, pattern)
                || !ExactScale(raw, scale)
                || !decimal.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                    CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            { Error("InvalidNumber", column, field, $"số phải từ {min.ToString(CultureInfo.InvariantCulture)} đến {max.ToString(CultureInfo.InvariantCulture)}, tối đa {scale} chữ số thập phân; Text dùng dấu chấm, không phân cách hàng nghìn."); return null; }
            return value;
        }

        private static bool ExactScale(string text, int scale)
        {
            var split = text.Split('e', 'E');
            var mantissa = split[0];
            if (split.Length > 1 && (!int.TryParse(split[1], CultureInfo.InvariantCulture, out var exponent) || Math.Abs((long)exponent) > 100)) return false;
            var exp = split.Length == 1 ? 0 : int.Parse(split[1], CultureInfo.InvariantCulture);
            var dot = mantissa.IndexOf('.');
            var decimals = dot < 0 ? 0 : mantissa.Length - dot - 1;
            var digits = mantissa.Replace(".", "").TrimStart('+', '-').TrimStart('0');
            if (digits.Length == 0) return true;
            var trimmed = digits.TrimEnd('0');
            return decimals - exp - (digits.Length - trimmed.Length) <= scale;
        }

        public DateTimeOffset? Date(string column, string field)
        {
            var cell = Cell(column, field, false);
            if (cell is null) return null;
            DateTime date;
            if (cell.DataType == XLDataType.DateTime) date = cell.GetDateTime();
            else if (cell.DataType == XLDataType.Text && DateTime.TryParseExact(cell.GetString().Trim(), "dd/MM/yyyy HH:mm",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) { }
            else { Error("InvalidDateTime", column, field, "dùng ô Date hoặc Text dd/MM/yyyy HH:mm (UTC+7)."); return null; }
            try { return new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Unspecified), TimeSpan.FromHours(7)).ToUniversalTime(); }
            catch (ArgumentException) { Error("InvalidDateTime", column, field, "ngày giờ ngoài phạm vi."); return null; }
        }

        public void Error(string code, string column, string field, string message)
        {
            var path = prefix + field;
            var fullMessage = $"Sheet {table.Sheet.Name}, dòng {row}, cột {column}: {message}";
            if (issues.Any(i => i.FieldPath == path && i.Code == code && i.Message == fullMessage)) return;
            issues.Add(new(code, "Error", fullMessage, table.Sheet.Name, row, column, path));
        }
    }
}
