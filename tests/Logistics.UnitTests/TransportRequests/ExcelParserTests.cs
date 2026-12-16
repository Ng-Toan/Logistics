using ClosedXML.Excel;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Tests.Shared;
using System.IO.Compression;
using System.Text;

namespace Logistics.UnitTests.TransportRequests;

public sealed class ExcelParserTests
{
    private sealed class Clock : TimeProvider
    { public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse("2026-10-26T00:00:00Z"); }
    private static async Task<TransportRequestImportResult> Parse(XLWorkbook book)
    { using var stream = ExcelWorkbooks.Save(book); return await new TransportRequestExcelParser(new Clock()).ParseAsync(stream); }

    [Fact]
    public async Task ShippedCurrentTemplateAcceptsWeightOnlyDataWithCorrectLinks()
    {
        using var book = new XLWorkbook(Path.Combine(AppContext.BaseDirectory, "Templates", "TransportRequest_Excel_WeightOnly.xlsx"));
        using var data = ExcelWorkbooks.Valid();
        Assert.Equal(ExcelTemplateV1.CurrentLotColumns, book.Worksheet("Lô hàng").Row(1).CellsUsed().Select(c => c.GetString()));
        foreach (var name in new[] { "Yêu cầu", "Điểm", "Lô hàng" })
        {
            var from = data.Worksheet(name); var to = book.Worksheet(name);
            foreach (var header in to.Row(1).CellsUsed())
            {
                var source = from.Row(1).CellsUsed().Single(c => c.GetString() == header.GetString()).Address.ColumnNumber;
                for (var row = 2; row <= from.LastRowUsed()!.RowNumber(); row++)
                    to.Cell(row, header.Address.ColumnNumber).Value = from.Cell(row, source).Value;
            }
        }
        var result = await Parse(book); Assert.False(result.HasErrors);
        Assert.Equal(200, result.CargoLots.Sum(l => l.WeightKg));
        Assert.All(result.CargoLots, l => { Assert.Null(l.VolumeM3); Assert.NotNull(l.PickupStopKey); Assert.NotNull(l.DeliveryStopKey); });
    }

    [Fact]
    public async Task CurrentColumnsAndLegacyGarbageVolumeKeepTheSameWeightAndStopMapping()
    {
        using var current = ExcelWorkbooks.Valid(); current.Worksheet("Lô hàng").Column(6).Delete();
        var fresh = await Parse(current); Assert.False(fresh.HasErrors);
        using var legacy = ExcelWorkbooks.Valid();
        legacy.Worksheet("Lô hàng").Cell(2, 6).Value = "không phải số";
        legacy.Worksheet("Lô hàng").Cell(3, 6).FormulaA1 = "1/0";
        var old = await Parse(legacy); Assert.False(old.HasErrors);
        Assert.Equal(fresh.CargoLots.Select(l => (l.Code, l.WeightKg, l.PickupStopCode, l.DeliveryStopCode)),
            old.CargoLots.Select(l => (l.Code, l.WeightKg, l.PickupStopCode, l.DeliveryStopCode)));
        Assert.All(old.CargoLots, l => Assert.Null(l.VolumeM3));
    }

    [Fact]
    public async Task MultipleRows_SharedStops_PhoneAndTotals_ArePreserved()
    {
        using var book = ExcelWorkbooks.Valid();
        var result = await Parse(book);
        Assert.False(result.HasErrors); Assert.True(result.CanPopulateForm); Assert.True(result.RequiresReview);
        Assert.Equal("Excel", result.Source); Assert.Equal(3, result.Stops.Count); Assert.Equal(2, result.CargoLots.Count);
        Assert.Equal("0901234567", result.Stops[0].ContactPhone);
        Assert.Equal(result.Stops[0].ClientKey, result.CargoLots[0].PickupStopKey);
        Assert.Equal(result.CargoLots[0].PickupStopKey, result.CargoLots[1].PickupStopKey);
        Assert.Equal(200, result.CargoLots.Sum(l => l.WeightKg));
        Assert.Equal(5, result.Stops.Select(s => s.ClientKey).Concat(result.CargoLots.Select(l => l.ClientKey)).Distinct().Count());
        Assert.Contains(result.Issues, i => i.Code == "MapConfirmationRequired" && i.Severity == "Warning");
        using var another = ExcelWorkbooks.Valid();
        Assert.NotEqual(result.Stops[0].ClientKey, (await Parse(another)).Stops[0].ClientKey);
    }

    [Fact]
    public async Task UnicodeAndColumnOrder_DoNotChangeMapping_FormattingDoesNotCreateRows()
    {
        using var book = ExcelWorkbooks.Valid();
        var sheet = book.Worksheet("Điểm"); sheet.Name = " ĐIỂM ".Normalize(NormalizationForm.FormD);
        for (var r = 1; r <= 4; r++)
        { var left = sheet.Cell(r, 1).Value; sheet.Cell(r, 1).Value = sheet.Cell(r, 6).Value; sheet.Cell(r, 6).Value = left; }
        foreach (var c in sheet.Row(1).CellsUsed()) c.Value = (" " + c.GetString().ToUpperInvariant() + " ").Normalize(NormalizationForm.FormD);
        sheet.Cell(1000000, 100).Style.Fill.BackgroundColor = XLColor.Red;
        var result = await Parse(book); Assert.False(result.HasErrors);
        Assert.Equal("L1", result.Stops[0].Code); Assert.Equal("Địa chỉ lấy", result.Stops[0].Address);
    }

    [Theory]
    [InlineData("sheet")][InlineData("missing")][InlineData("duplicate")][InlineData("requestRows")]
    [InlineData("merged")][InlineData("version")][InlineData("noAccents")]
    public async Task StructuralProblems_AreFatal(string problem)
    {
        using var book = ExcelWorkbooks.Valid(); var sheet = book.Worksheet("Điểm");
        switch (problem)
        {
            case "sheet": book.Worksheet("Lô hàng").Delete(); break;
            case "missing": sheet.Cell(1, 6).Clear(); break;
            case "duplicate": sheet.Cell(1, 10).Value = " mã ĐIỂM ".Normalize(NormalizationForm.FormD); break;
            case "requestRows": book.Worksheet("Yêu cầu").Cell(3, 1).Value = 1; break;
            case "merged": sheet.Range("A2:B2").Merge(); break;
            case "version": book.Worksheet("Yêu cầu").Cell(2, 1).Value = 2; break;
            case "noAccents": sheet.Cell(1, 1).Value = "Ma diem"; break;
        }
        await Assert.ThrowsAsync<ExcelImportFileException>(() => Parse(book));
    }

    [Fact]
    public async Task InvalidRowsRetainRawData_AndNeverGuessLinksOrDropRows()
    {
        using var book = ExcelWorkbooks.Valid(); var stops = book.Worksheet("Điểm");
        stops.Cell(5, 1).Value = "l1"; // partial duplicate, not silently dropped
        stops.Cell(7, 1).Value = "bad code";
        var lots = book.Worksheet("Lô hàng"); lots.Cell(2, 9).Value = "G99"; lots.Cell(3, 9).Value = "L1";
        lots.Cell(3, 1).Value = "lo2";
        var result = await Parse(book);
        Assert.Equal(5, result.Stops.Count); Assert.Equal(7, result.Stops.Last().Row);
        Assert.All(result.CargoLots, l => { Assert.Null(l.PickupStopKey); Assert.Null(l.DeliveryStopKey); });
        Assert.Equal("G99", result.CargoLots[0].RawValues["Mã điểm giao"]);
        Assert.Contains(result.Issues, i => i.Code == "DuplicateCode" && i.Sheet == "Lô hàng");
        Assert.Contains(result.Issues, i => i.Code == "InvalidCode");
        Assert.Contains(result.Issues, i => i.FieldPath == "CargoLots[0].DeliveryStopKey" && i.Row == 2 && i.Column == "Mã điểm giao");
    }

    [Theory]
    [InlineData("1,5")][InlineData("1 000")][InlineData("1kg")][InlineData("0")][InlineData("-1")]
    [InlineData("1.0001")][InlineData("100000000000")][InlineData("999999999999999999999999999999999999999")]
    [InlineData("1e2")][InlineData("0.123000000000000000000000000000000001")]
    public async Task InvalidNumbers_KeepRawAndNullWithoutRounding(string value)
    {
        using var book = ExcelWorkbooks.Valid(); book.Worksheet("Lô hàng").Cell(2, 5).Value = value;
        var result = await Parse(book); Assert.Null(result.CargoLots[0].WeightKg);
        Assert.Equal(value, result.CargoLots[0].RawValues["Tổng khối lượng (kg)"]);
        Assert.Contains(result.Issues, i => i.Code == "InvalidNumber" && i.FieldPath == "CargoLots[0].WeightKg");
        Assert.Equal(100, result.CargoLots[1].WeightKg);
    }

    [Fact]
    public async Task PrecisionAndAggregatesRespectDatabaseRanges()
    {
        using var book = ExcelWorkbooks.Valid(); var lots = book.Worksheet("Lô hàng");
        lots.Cell(2, 7).Value = "9999999999999999.99";
        lots.Cell(3, 7).Value = "1.001";
        for (var row = 2; row <= 3; row++) { lots.Cell(row, 5).Value = "99999999999.999"; lots.Cell(row, 6).Value = "99999999999.999"; }
        var result = await Parse(book);
        Assert.Equal(9999999999999999.99m, result.CargoLots[0].DeclaredValue);
        Assert.Null(result.CargoLots[1].DeclaredValue);
        Assert.Contains(result.Issues, i => i.Code == "TotalOverflow" && i.FieldPath == "TotalWeightKg");
        Assert.DoesNotContain(result.Issues, i => i.FieldPath?.Contains("Volume") == true);
    }

    [Fact]
    public async Task NumericXmlIsUsedWithoutDoubleRounding()
    {
        using var book = ExcelWorkbooks.Valid(); book.Worksheet("Lô hàng").Cell(2, 7).Value = 1;
        using var stream = ExcelWorkbooks.Save(book);
        // A legal numeric cell with greater precision than a double, as supplied by another writer.
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, true))
        {
            var entry = zip.GetEntry("xl/worksheets/sheet3.xml")!;
            string data; using (var reader = new StreamReader(entry.Open())) data = await reader.ReadToEndAsync();
            var doc = System.Xml.Linq.XDocument.Parse(data);
            System.Xml.Linq.XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            doc.Descendants(ns + "c").Single(c => (string?)c.Attribute("r") == "G2").Element(ns + "v")!.Value = "9999999999999999.99";
            entry.Delete(); using var writer = new StreamWriter(zip.CreateEntry("xl/worksheets/sheet3.xml").Open());
            await writer.WriteAsync(doc.ToString());
        }
        stream.Position = 0;
        var result = await new TransportRequestExcelParser(new Clock()).ParseAsync(stream);
        Assert.Equal(9999999999999999.99m, result.CargoLots[0].DeclaredValue);
    }

    [Fact]
    public async Task DatesUseVietnamTimeAndExistingPastTimeRules()
    {
        using var book = ExcelWorkbooks.Valid(); var request = book.Worksheet("Yêu cầu");
        request.Cell(2, 3).Value = "27/10/2026 08:30";
        request.Cell(2, 4).Value = new DateTime(2026, 10, 27, 10, 0, 0);
        var stops = book.Worksheet("Điểm"); stops.Cell(2, 7).Value = "25/10/2026 08:00";
        stops.Cell(2, 8).Value = "25/10/2026 07:00";
        stops.Cell(3, 7).Value = "27/10/2026 08:00";
        stops.Cell(4, 7).Value = "10/27/2026 08:00"; stops.Cell(4, 8).Value = 45000;
        var result = await Parse(book);
        Assert.Equal(DateTimeOffset.Parse("2026-10-27T01:30:00Z"), result.RequestedPickupAt);
        Assert.Equal(DateTimeOffset.Parse("2026-10-27T03:00:00Z"), result.RequestedDeliveryAt);
        Assert.DoesNotContain(result.Issues, i => i.FieldPath.Contains("Window"));
    }

    [Fact]
    public async Task FormulaAndNumericPhoneCannotMasqueradeAsValidData()
    {
        using var book = ExcelWorkbooks.Valid(); book.Worksheet("Lô hàng").Cell(2, 5).FormulaA1 = "1+2";
        book.Worksheet("Điểm").Cell(2, 5).Value = 901234567;
        var result = await Parse(book);
        Assert.Null(result.CargoLots[0].WeightKg); Assert.Equal("=1+2", result.CargoLots[0].RawValues["Tổng khối lượng (kg)"]);
        Assert.Null(result.Stops[0].ContactPhone);
        Assert.Contains(result.Issues, i => i.Code == "FormulaNotAllowed"); Assert.Contains(result.Issues, i => i.Code == "TextRequired");
    }

    [Theory][InlineData("stops")][InlineData("lots")]
    public async Task RowLimitsAreEnforced(string kind)
    {
        using var book = ExcelWorkbooks.Valid(); var sheet = book.Worksheet(kind == "stops" ? "Điểm" : "Lô hàng");
        var limit = kind == "stops" ? 100 : 1000;
        for (var row = 2; row <= limit + 2; row++) sheet.Cell(row, 1).Value = "X" + row;
        await Assert.ThrowsAsync<ExcelImportFileException>(() => Parse(book));
    }

    [Theory][InlineData(0)][InlineData(100)][InlineData(5 * 1024 * 1024 + 1)]
    public async Task EmptyCorruptOrOversizedFilesAreRejected(int length)
    {
        using var stream = new MemoryStream(new byte[length]);
        var exception = await Assert.ThrowsAsync<ExcelImportFileException>(() => new TransportRequestExcelParser(new Clock()).ParseAsync(stream));
        Assert.Equal(length > 5 * 1024 * 1024, exception.TooLarge);
        Assert.DoesNotContain("Exception", exception.Message);
    }

    [Fact]
    public async Task ZipBombAndTooManyEntriesAreRejectedBeforeClosedXml()
    {
        foreach (var many in new[] { false, true })
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
                for (var i = 0; i < (many ? 129 : 1); i++)
                { using var entry = zip.CreateEntry($"part{i}.xml").Open(); entry.Write(new byte[many ? 1 : 11 * 1024 * 1024]); }
            stream.Position = 0;
            await Assert.ThrowsAsync<ExcelImportFileException>(() => new TransportRequestExcelParser(new Clock()).ParseAsync(stream));
        }
    }

    [Fact]
    public async Task CancellationIsNotConvertedToFileError()
    {
        using var book = ExcelWorkbooks.Valid(); using var stream = ExcelWorkbooks.Save(book);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new TransportRequestExcelParser(new Clock()).ParseAsync(stream, cts.Token));
    }

    [Fact]
    public async Task LegacyTemplateKeepsExactHeadersAndReportsUnknownHandlingForReview()
    {
        using var template = new XLWorkbook(Path.Combine(AppContext.BaseDirectory, "Templates", "TransportRequest_Excel_V1.xlsx"));
        using var filled = ExcelWorkbooks.Valid();
        Assert.Equal(new[] { "Yêu cầu", "Điểm", "Lô hàng", "Hướng dẫn" }, template.Worksheets.Select(s => s.Name));
        foreach (var (name, columns) in new[] { ("Yêu cầu", ExcelTemplateV1.RequestColumns), ("Điểm", ExcelTemplateV1.StopColumns), ("Lô hàng", ExcelTemplateV1.LotColumns) })
        {
            Assert.Equal(columns, template.Worksheet(name).Row(1).CellsUsed().Select(c => c.GetString()));
            foreach (var cell in filled.Worksheet(name).CellsUsed().Where(c => c.Address.RowNumber > 1 && c.Address.ColumnNumber <= columns.Count))
                template.Worksheet(name).Cell(cell.Address.RowNumber, cell.Address.ColumnNumber).Value = cell.Value;
        }
        Assert.Equal("@", template.Worksheet("Điểm").Cell(2, 5).Style.NumberFormat.Format);
        var result=await Parse(template);Assert.False(result.HasErrors);Assert.Equal(3,result.Issues.Count(i=>i.Code=="MissingHandlingProvider"));
    }

    [Fact]
    public async Task DuplicateSequencesMissingKindsAndLengthsAreReportedWithoutLosingRawValues()
    {
        using var book = ExcelWorkbooks.Valid(); var stops = book.Worksheet("Điểm");
        stops.Cell(2, 2).Value = "Giao"; stops.Cell(3, 3).Value = "1";
        stops.Cell(2, 4).Value = new string('a', 151); stops.Cell(2, 6).Value = "abc";
        book.Worksheet("Lô hàng").Cell(2, 2).Value = new string('b', 201);
        var result = await Parse(book);
        Assert.Contains(result.Issues, i => i.Code == "MissingPickup");
        Assert.Equal(2, result.Issues.Count(i => i.Code == "DuplicateSequence"));
        foreach (var path in new[] { "Stops[0].ContactName", "Stops[0].Address", "CargoLots[0].CargoName" })
            Assert.Contains(result.Issues, i => i.FieldPath == path);
    }

    [Fact]
    public async Task OptionalColumnsCanBeOmittedAndLegacyVolumeIsIgnored()
    {
        using var book = ExcelWorkbooks.Valid(); var lots = book.Worksheet("Lô hàng");
        lots.Cell(1, 10).Clear(); lots.Cell(1, 7).Clear(); lots.Cell(2, 6).Value = "0";
        var result = await Parse(book); Assert.Null(result.CargoLots[0].VolumeM3);
        Assert.DoesNotContain(result.Issues, i => i.FieldPath?.Contains("Volume") == true);
    }

    [Fact]
    public async Task FormulaWithCachedValueIsRejectedAndGuideDoesNotParticipateInParsing()
    {
        using var book = ExcelWorkbooks.Valid(); book.Worksheet("Lô hàng").Cell(2, 5).FormulaA1 = "1+2";
        book.Worksheet("Hướng dẫn").Cell(2, 1).FormulaA1 = "10+20";
        using var stream = new MemoryStream(); book.SaveAs(stream, new SaveOptions { EvaluateFormulasBeforeSaving = true }); stream.Position = 0;
        var result = await new TransportRequestExcelParser(new Clock()).ParseAsync(stream);
        Assert.Null(result.CargoLots[0].WeightKg); Assert.Contains(result.Issues, i => i.Code == "FormulaNotAllowed");
        Assert.DoesNotContain(result.Issues, i => i.Sheet == "Hướng dẫn");
    }

    [Fact]
    public async Task EncryptedOfficeContainerSignatureIsNotTreatedAsReadableXlsx()
    {
        // Password-encrypted OOXML is an OLE container, not an OPC ZIP. This tests rejection of that container signature.
        using var stream = new MemoryStream(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 });
        await Assert.ThrowsAsync<ExcelImportFileException>(() => new TransportRequestExcelParser(new Clock()).ParseAsync(stream));
    }

    [Fact]
    public async Task DtdExternalRelationshipsAndNormalizedDuplicateSheetsAreRejected()
    {
        foreach (var kind in new[] { "dtd", "external", "duplicateSheet" })
        {
            using var book = ExcelWorkbooks.Valid();
            if (kind == "duplicateSheet") book.AddWorksheet("Điểm");
            using var stream = ExcelWorkbooks.Save(book);
            if (kind != "duplicateSheet")
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, true))
                {
                    using var writer = new StreamWriter(zip.CreateEntry("extra.xml").Open());
                    await writer.WriteAsync(kind == "dtd" ? "<!DOCTYPE root [<!ENTITY x SYSTEM 'file:///not-read'>]><root>&x;</root>"
                        : "<Relationships><Relationship Id='x' TargetMode='External' Target='https://example.invalid'/></Relationships>");
                }
            stream.Position = 0;
            await Assert.ThrowsAsync<ExcelImportFileException>(() => new TransportRequestExcelParser(new Clock()).ParseAsync(stream));
        }
    }

    [Fact]
    public async Task HeaderTimeOrderAndMissingCustomerAreIndependentValidationIssues()
    {
        using var book = ExcelWorkbooks.Valid(); var sheet = book.Worksheet("Yêu cầu");
        sheet.Cell(2, 2).Clear(); sheet.Cell(2, 3).Value = "27/10/2026 10:00";
        sheet.Cell(2, 4).Value = "27/10/2026 09:00";
        var result = await Parse(book); Assert.Null(result.CustomerCode);
        Assert.Contains(result.Issues, i => i.FieldPath == "CustomerCode" && i.Code == "Required");
        Assert.Contains(result.Issues, i => i.FieldPath == "RequestedDeliveryAt" && i.Code == "Validation");
    }

    [Fact]
    public async Task DatabaseIdsAndTokensAreNeverMapped_AndFormulasInExtraColumnsAreRejected()
    {
        using var book = ExcelWorkbooks.Valid(); var sheet = book.Worksheet("Điểm");
        sheet.Cell(1, 10).Value = "Id"; sheet.Cell(2, 10).Value = 123;
        sheet.Cell(1, 11).Value = "LocationConfirmationToken"; sheet.Cell(2, 11).Value = "forged";
        sheet.Cell(1, 12).Value = "Phiên bản mẫu"; sheet.Cell(2, 12).FormulaA1 = "1+2";
        var result = await Parse(book); Assert.Contains(result.Issues, i => i.Code == "IgnoredColumn");
        Assert.Contains(result.Issues, i => i.Code == "FormulaNotAllowed" && i.Column == "Phiên bản mẫu");
        Assert.Equal("123", result.Stops[0].RawValues["Id"]);
        Assert.Equal(result.Stops[0].ClientKey, result.CargoLots[0].PickupStopKey);
    }
}

public sealed class HandlingExcelTests
{
    [Theory][InlineData("Khách tự bố trí","CUSTOMER")][InlineData("Thuê công ty","COMPANY")][InlineData("CUSTOMER","CUSTOMER")][InlineData("COMPANY","COMPANY")]
    public async Task ImportsPerPointChoiceWithoutChangingCargoLinks(string text,string expected)
    {
        using var book=ExcelWorkbooks.Valid();var points=book.Worksheet("Điểm");points.Cell(1,10).Value="Bên bốc/dỡ";
        for(var row=2;row<=4;row++)points.Cell(row,10).Value=text;
        using var stream=ExcelWorkbooks.Save(book);var result=await new TransportRequestExcelParser(TimeProvider.System).ParseAsync(stream);
        Assert.All(result.Stops,s=>Assert.Equal(expected,s.HandlingProvider));Assert.All(result.CargoLots,l=>{Assert.NotNull(l.PickupStopKey);Assert.NotNull(l.DeliveryStopKey);});
        Assert.DoesNotContain(result.Issues,i=>i.FieldPath.EndsWith(".HandlingProvider"));
    }
    [Fact] public async Task MissingChoiceRemainsUnknownAndReportsEachPointForReview()
    {
        using var book=ExcelWorkbooks.Valid();book.Worksheet("Điểm").Column(10).Delete();using var stream=ExcelWorkbooks.Save(book);var result=await new TransportRequestExcelParser(TimeProvider.System).ParseAsync(stream);
        Assert.All(result.Stops,s=>Assert.Null(s.HandlingProvider));Assert.Equal(3,result.Issues.Count(i=>i.FieldPath.EndsWith(".HandlingProvider")));
    }
    [Fact] public async Task UnknownChoiceIsNotSilentlyMappedToCustomer()
    {
        using var book=ExcelWorkbooks.Valid();book.Worksheet("Điểm").Cell(1,10).Value="Bên bốc/dỡ";book.Worksheet("Điểm").Cell(2,10).Value="Tự đoán";
        using var stream=ExcelWorkbooks.Save(book);var result=await new TransportRequestExcelParser(TimeProvider.System).ParseAsync(stream);Assert.Null(result.Stops[0].HandlingProvider);
        Assert.Contains(result.Issues,i=>i.FieldPath=="Stops[0].HandlingProvider"&&i.Code=="InvalidHandlingProvider"&&i.Severity=="Error");
    }
}
