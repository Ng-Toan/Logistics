using ClosedXML.Excel;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Tests.Shared;
namespace Logistics.UnitTests.TransportRequests;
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
