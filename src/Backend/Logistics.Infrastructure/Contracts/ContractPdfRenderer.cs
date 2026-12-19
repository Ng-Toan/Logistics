using System.Globalization;
using Logistics.Application.Contracts;
using Logistics.Application.Quotations;
using Logistics.Contracts.Contracts;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;

namespace Logistics.Infrastructure.Contracts;

public sealed class ContractPdfRenderer : IContractPdfRenderer
{
    private static readonly object Fonts=new();
    public Task<byte[]> RenderAsync(string number,ContractSnapshotData snapshot,ContractTermsInput terms,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(snapshot.Customer.CustomerType is not ("INDIVIDUAL" or "BUSINESS"))
            throw new ContractUnavailableException("Snapshot thiếu loại khách; không render lại từ hồ sơ hiện tại.");
        lock(Fonts)
        {
            if(GlobalFontSettings.FontResolver is null)
                GlobalFontSettings.FontResolver=new ContractFontResolver();
        }
        var doc=new Document();doc.Info.Title=$"Hợp đồng {number} - phiên bản {snapshot.ContractVersion}";
        doc.Styles[StyleNames.Normal]!.Font.Name="LogisticsSans";doc.Styles[StyleNames.Normal]!.Font.Size=10;
        doc.Styles[StyleNames.Normal]!.ParagraphFormat.SpaceAfter=Unit.FromPoint(6);
        var section=doc.AddSection();section.PageSetup.PageFormat=PageFormat.A4;
        section.PageSetup.TopMargin=Unit.FromCentimeter(2);section.PageSetup.BottomMargin=Unit.FromCentimeter(2);
        section.PageSetup.LeftMargin=Unit.FromCentimeter(2);section.PageSetup.RightMargin=Unit.FromCentimeter(2);
        var logo = snapshot.CompanyLogoBytes;
        if (logo is null) {
            using var resource = typeof(QuotationSheetTemplate).Assembly.GetManifestResourceStream("Logistics.Quotations.Utc2Logo");
            if (resource is not null) { using var buffer=new MemoryStream();resource.CopyTo(buffer);logo=buffer.ToArray(); }
        }
        if (logo is {Length:>0}) { var image=section.AddImage("base64:"+Convert.ToBase64String(logo));image.Width=Unit.FromCentimeter(2);image.LockAspectRatio=true; }
        if (!string.IsNullOrWhiteSpace(snapshot.CompanyEmail)) section.AddParagraph("Liên hệ: "+snapshot.CompanyEmail);
        var footer=section.Footers.Primary.AddParagraph();footer.Format.Alignment=ParagraphAlignment.Right;
        footer.AddText($"{number} / v{snapshot.ContractVersion} - Trang ");footer.AddPageField();footer.AddText(" / ");footer.AddNumPagesField();
        void Heading(string text){var p=section.AddParagraph(text);p.Format.Font.Bold=true;p.Format.Font.Size=12;p.Format.SpaceBefore=Unit.FromPoint(10);p.Format.KeepWithNext=true;}
        var nation=section.AddParagraph("CỘNG HÒA XÃ HỘI CHỦ NGHĨA VIỆT NAM");nation.Format.Alignment=ParagraphAlignment.Center;nation.Format.Font.Bold=true;nation.Format.Font.Size=11;
        var motto=section.AddParagraph("Độc lập – Tự do – Hạnh phúc");motto.Format.Alignment=ParagraphAlignment.Center;
        motto.Format.SpaceAfter=Unit.FromPoint(22);
        var title=section.AddParagraph("HỢP ĐỒNG VẬN CHUYỂN HÀNG HÓA");title.Format.Alignment=ParagraphAlignment.Center;title.Format.Font.Size=15;title.Format.Font.Bold=true;
        var code=section.AddParagraph($"Số {number} - Phiên bản {snapshot.ContractVersion}");code.Format.Alignment=ParagraphAlignment.Center;
        section.AddParagraph("Chúng tôi gồm có:").Format.SpaceBefore=Unit.FromPoint(14);
        void Party(string label,SnapshotParty party,string representative,string role,bool individual=false)
        {
            Heading($"{label}: {WrapTokens(party.Name)}");
            var fields=new List<(string Label,string? Value)>{("Địa chỉ",party.Address),("Điện thoại",party.Phone),("Email",party.Email)};
            if(!individual||!string.IsNullOrWhiteSpace(party.TaxCode))fields.Add(("Mã số thuế",party.TaxCode));
            fields.Add((individual?"Người ký (tự ký)":"Người đại diện",individual?party.Name:representative));
            if(!individual)fields.Add(("Chức vụ",role));
            foreach(var field in fields)
                section.AddParagraph($"{field.Label}: {(string.IsNullOrWhiteSpace(field.Value)?"Chưa cung cấp":WrapTokens(field.Value))}");
        }
        var individual=snapshot.Customer.CustomerType=="INDIVIDUAL";
        Party("BÊN CHỦ HÀNG (BÊN A)",snapshot.Customer,terms.CustomerRepresentative,terms.CustomerTitle,individual);
        Party("BÊN VẬN CHUYỂN (BÊN B)",snapshot.Issuer,terms.IssuerRepresentative,terms.IssuerTitle);
        section.AddParagraph("Hai bên cùng thỏa thuận nội dung vận chuyển theo yêu cầu và báo giá đã được chấp nhận như sau:").Format.SpaceBefore=Unit.FromPoint(12);
        Heading("Điều 1. Phạm vi dịch vụ theo yêu cầu đã được duyệt");
        section.AddParagraph($"Yêu cầu #{snapshot.RequestId}; báo giá #{snapshot.QuotationId}, phiên bản {snapshot.QuotationVersion}. Nội dung và số tiền theo báo giá đã được chấp nhận.");
        foreach(var stop in snapshot.Stops.OrderBy(x=>x.Sequence))section.AddParagraph($"{stop.Sequence}. {(stop.Type=="PICKUP"?"Lấy":"Giao")}: {stop.Address}");
        foreach(var cargo in snapshot.CargoLots)section.AddParagraph($"{cargo.Name}: {cargo.Quantity:0.###} {cargo.Unit}; điểm lấy #{cargo.PickupStopId}, điểm giao #{cargo.DeliveryStopId}.");
        if(snapshot.PricingBasis is { } pricingBasis) section.AddParagraph(pricingBasis.HandlingSummary);
        Heading("Điều 2. Giá trị và thanh toán");
        var table=section.AddTable();table.Borders.Width=0.3;table.Borders.Color=Colors.LightGray;
        foreach(var width in new[]{7.8,2.0,3.2,4.0})table.AddColumn(Unit.FromCentimeter(width));
        var header=table.AddRow();header.HeadingFormat=true;header.Shading.Color=Color.FromRgb(235,242,253);header.Format.Font.Bold=true;
        var labels=new[]{"Khoản phí","Số lượng","Đơn giá (VND)","Thành tiền (VND)"};for(var i=0;i<4;i++)header.Cells[i].AddParagraph(labels[i]);
        foreach(var item in snapshot.Charges){var row=table.AddRow();row.Cells[0].AddParagraph(item.Description);row.Cells[1].AddParagraph(item.Quantity.ToString("0.###",CultureInfo.InvariantCulture));row.Cells[2].AddParagraph(Money(item.UnitPrice));row.Cells[3].AddParagraph(Money(item.Amount));for(var i=1;i<4;i++)row.Cells[i].Format.Alignment=ParagraphAlignment.Right;}
        section.AddParagraph($"Tổng tiền khách thanh toán: {Money(snapshot.Amounts.TotalAmount)} VND.").Format.Font.Bold=true;
        section.AddParagraph($"Cọc {snapshot.Amounts.DepositPercentage:0.##}%: {Money(snapshot.Amounts.DepositAmount)} VND. Còn lại: {Money(snapshot.Amounts.RemainingAmount)} VND.");
        Heading("Điều 3. Hạn thanh toán cọc");
        section.AddParagraph("Hạn bắt đầu thanh toán cọc là 48 giờ từ lần đầu hệ thống ghi nhận gửi thành công email hợp đồng đã ký kèm liên kết thanh toán. Gửi lại không gia hạn. Quá hạn mà chưa thanh toán cọc thì hợp đồng ngừng hiệu lực sau khi đối soát kết quả thanh toán; giao dịch bắt đầu trong hạn vẫn được xác minh. Trạng thái thanh toán do hệ thống thanh toán xác định.");
        Heading("Điều 4. Điều khoản đã được kiểm tra");section.AddParagraph(WrapTokens(terms.LegalTerms));
        if(!string.IsNullOrWhiteSpace(terms.LegalTermsVersion))
            section.AddParagraph($"Phiên bản điều khoản: {terms.LegalTermsVersion}");
        if(!string.IsNullOrWhiteSpace(terms.Notes)){Heading("Ghi chú");section.AddParagraph(WrapTokens(terms.Notes));}
        Heading("ĐẠI DIỆN CÁC BÊN");
        var sign=section.AddTable();sign.AddColumn(Unit.FromCentimeter(8.5));sign.AddColumn(Unit.FromCentimeter(8.5));var signatures=sign.AddRow();signatures.KeepWith=0;
        signatures.Cells[0].AddParagraph((individual?"BÊN A\n"+WrapTokens(snapshot.Customer.Name):"ĐẠI DIỆN BÊN A\n"+WrapTokens(terms.CustomerRepresentative))+"\n(Ký, ghi rõ họ tên)");signatures.Cells[1].AddParagraph("ĐẠI DIỆN BÊN B\nBÊN VẬN CHUYỂN\n(Ký, ghi rõ họ tên)");
        signatures.Format.Alignment=ParagraphAlignment.Center;signatures.Height=Unit.FromCentimeter(4);signatures.HeightRule=RowHeightRule.AtLeast;
        var renderer=new PdfDocumentRenderer{Document=doc};renderer.RenderDocument();
        using var stream=new MemoryStream();renderer.PdfDocument.Save(stream,false);return Task.FromResult(stream.ToArray());
    }
    private static string Money(decimal n)=>n.ToString("N0",CultureInfo.GetCultureInfo("vi-VN"));
    private static string WrapTokens(string text)=>System.Text.RegularExpressions.Regex.Replace(text,@"\S{46,}",m=>string.Join("\n",m.Value.Chunk(45).Select(c=>new string(c))));
}

// Production deployments provide licensed TTF files via these process configuration
// paths. On Windows, Segoe UI installed on the machine is used without redistribution.
internal sealed class ContractFontResolver : IFontResolver
{
    public FontResolverInfo ResolveTypeface(string family,bool bold,bool italic)=>new(bold?"bold":"regular");
    public byte[] GetFont(string face)
    {
        var path=Environment.GetEnvironmentVariable(face=="bold"?"LOGISTICS_CONTRACT_FONT_BOLD":"LOGISTICS_CONTRACT_FONT_REGULAR");
        if(string.IsNullOrWhiteSpace(path) && OperatingSystem.IsWindows())path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts),face=="bold"?"segoeuib.ttf":"segoeui.ttf");
        if(string.IsNullOrWhiteSpace(path)||!File.Exists(path))throw new ContractUnavailableException("Thiếu font TTF hỗ trợ tiếng Việt cho PDF hợp đồng.");
        return File.ReadAllBytes(path);
    }
}
