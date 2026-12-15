using ClosedXML.Excel;
using Logistics.Infrastructure.TransportRequests;

namespace Logistics.Tests.Shared;

internal static class ExcelWorkbooks
{
    internal static XLWorkbook Valid()
    {
        var book = new XLWorkbook();
        var request = book.AddWorksheet("Yêu cầu");
        Headers(request, ExcelTemplateV1.RequestColumns);
        request.Cell(2, 1).Value = 1;
        request.Cell(2, 2).Value = "KH-TEST";
        var stops = book.AddWorksheet("Điểm"); Headers(stops, ExcelTemplateV1.CurrentStopColumns);
        string[][] rows = [ ["L1", "Lấy", "1", "Liên hệ A", "0901234567", "Địa chỉ lấy"],
            ["G1", "Giao", "2", "Liên hệ B", "02831234567", "Địa chỉ giao"],
            ["G2", "Giao", "3", "Liên hệ C", "0901234567", "Địa chỉ giao khác"] ];
        for (var row = 0; row < rows.Length; row++)
            for (var col = 0; col < rows[row].Length; col++) stops.Cell(row + 2, col + 1).Value = rows[row][col];
        for(var row=2;row<=4;row++) stops.Cell(row,10).Value="Khách tự bố trí";
        var lots = book.AddWorksheet("Lô hàng"); Headers(lots, ExcelTemplateV1.LotColumns);
        for (var row = 2; row <= 3; row++)
        {
            lots.Cell(row, 1).Value = "LO" + row; lots.Cell(row, 2).Value = "Hàng kiểm thử";
            lots.Cell(row, 3).Value = "kiện"; lots.Cell(row, 4).Value = 10;
            lots.Cell(row, 5).Value = 100; lots.Cell(row, 8).Value = "L1";
            lots.Cell(row, 9).Value = row == 2 ? "G1" : "G2";
        }
        book.AddWorksheet("Hướng dẫn").Cell(1, 1).Value = "Không parse sheet này.";
        return book;
    }

    internal static void Headers(IXLWorksheet sheet, IReadOnlyList<string> columns)
    { for (var i = 0; i < columns.Count; i++) sheet.Cell(1, i + 1).Value = columns[i]; }

    internal static MemoryStream Save(XLWorkbook workbook)
    {
        var stream = new MemoryStream(); workbook.SaveAs(stream); stream.Position = 0; return stream;
    }
}
