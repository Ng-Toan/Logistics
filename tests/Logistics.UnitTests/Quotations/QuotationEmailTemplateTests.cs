using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
namespace Logistics.UnitTests.Quotations;
public sealed class QuotationEmailTemplateTests
{
    [Fact]
    public void Shared_sheet_preview_has_recipient_request_and_final_amount_without_writing_business_data()
    {
        var data = new QuotationPublicPage("QUO-PREVIEW", 1,
            new DateTimeOffset(2030, 1, 10, 10, 15, 0, TimeSpan.FromHours(7)), 100013m,
            [new("Phí vận chuyển kiểm thử", 1, 100000, 100000), new("Phí bốc xếp kiểm thử", .125m, 100, 13)], false, "")
            { CustomerName = "KHÁCH KIỂM THỬ — KHÔNG GỬI", RequestCode = "REQ-PREVIEW" };
        var html = QuotationSheetTemplate.Document(QuotationSheetTemplate.Body(data), "Mẫu xem trước — không phải báo giá đã phát hành");
        Assert.DoesNotContain("REQ-PREVIEW", html);
        Assert.Contains(System.Net.WebUtility.HtmlEncode(data.CustomerName), html);
        Assert.Contains("100,013", html);
        Assert.DoesNotContain("<form", html);
        var directory = Path.Combine(Path.GetTempPath(), "log25-template-preview");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "quotation-sheet-preview.html"), html);
        var snapshot = Snapshot() with {
            Quotation = Snapshot().Quotation with { QuotationNumber = data.Number, CustomerName = data.CustomerName!, RequestCode = data.RequestCode!, TotalAmount = data.Total, SubtotalAmount = data.Total },
            Items = data.Lines.Select((line, index) => new QuotationChargeResponse(index + 1, "Adjustment", line.Description, line.Quantity, line.UnitPrice, line.Amount, index + 1)).ToArray()
        };
        File.WriteAllText(Path.Combine(directory, "quotation-email-preview.html"),
            QuotationEmailTemplate.Render(snapshot, new("https://example.invalid/preview-not-an-issued-quotation")).HtmlBody);
    }

    [Fact]
    public void Utc2_logo_is_the_exact_supplied_png_bundled_without_remote_fetches()
    {
        var html = QuotationSheetTemplate.Body(new("QUO-PREVIEW", 1, DateTimeOffset.UtcNow, 0, [], false, ""));
        var match = System.Text.RegularExpressions.Regex.Match(html, "data:image/png;base64,([^\"]+)");
        Assert.True(match.Success);
        var bytes = Convert.FromBase64String(match.Groups[1].Value);
        Assert.Equal("2DCB39EB6148A74C39C7A086F7ED05D3F339289A4F74E90851B6C0E760BE9AF9",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
        Assert.DoesNotContain("➜", html);
    }

    private static QuotationDetailResponse Snapshot() => new(
        new(1, "QUO-000001", 2, "REQ-test", "<script>bad()</script>", 3, "Sent", 13m, 0, 13m,
            new DateTimeOffset(2030, 1, 10, 3, 15, 0, TimeSpan.Zero), null, 4),
        null, null, "customer@example.invalid", "0901234567", true, true, DateTimeOffset.MinValue, DateTimeOffset.MinValue,
        [new(1, "Weight", "<img src=x onerror=bad()>", 0.125m, 100m, 13m, 1)], null);
    [Fact]
    public void Formal_sheet_uses_project_fields_final_price_and_a_read_only_review_link()
    {
        var snapshot = Snapshot() with {
            Quotation = Snapshot().Quotation with { CustomerName = "Khách kiểm thử", TotalAmount = 100013m, SubtotalAmount = 100013m },
            Items = [new(1, "Adjustment", "Phí vận chuyển", 1, 100000, 100000, 1), new(2, "Adjustment", "Phí bốc xếp", .125m, 100, 13, 2)]
        };
        var email = QuotationEmailTemplate.Render(snapshot, new("https://example.invalid/quotation-response?token=test-only"));
        var content = email with { HtmlBody = QuotationSheetTemplate.Body(new(snapshot.Quotation.QuotationNumber, snapshot.Quotation.VersionNumber, snapshot.Quotation.ValidUntil, snapshot.Quotation.TotalAmount, snapshot.Items.OrderBy(i=>i.SequenceNumber).Select(i=>new QuotationPublicLine(i.Description,i.Quantity,i.UnitPrice,i.Amount)).ToArray(),false,""){CustomerName=snapshot.Quotation.CustomerName,RequestCode=snapshot.Quotation.RequestCode}) };
        Assert.Contains("BẢNG BÁO GIÁ", content.HtmlBody);
        Assert.Contains("QUO-000001", content.HtmlBody);
        Assert.DoesNotContain("REQ-test", content.HtmlBody);
        Assert.Contains(System.Net.WebUtility.HtmlEncode("Khách kiểm thử"), content.HtmlBody);
        Assert.Contains("TỔNG CỘNG (VND)", content.HtmlBody);
        Assert.Contains("100,013", content.HtmlBody);
        Assert.Contains("0.125", content.HtmlBody);
        Assert.Contains("giá cuối cùng", content.HtmlBody);
        Assert.Contains("<tfoot>", content.HtmlBody);
        Assert.DoesNotContain("chưa bao gồm", content.HtmlBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("VAT 0%", content.HtmlBody);
        Assert.DoesNotContain("thuế", content.HtmlBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ĐVT", content.HtmlBody); // Quote fee lines have no unit field.
        Assert.Contains("CÔNG TY LOGISTICS", content.HtmlBody);
        Assert.Contains("451 Lê Văn Việt", content.HtmlBody);
        Assert.DoesNotContain("<form", content.HtmlBody);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(email.HtmlBody, "<a class=").Cast<System.Text.RegularExpressions.Match>());
        Assert.DoesNotContain("<table", email.HtmlBody); Assert.DoesNotContain("REQ-test", email.HtmlBody); Assert.Contains("THÔNG BÁO BÁO GIÁ VẬN CHUYỂN", email.HtmlBody);
        Assert.Equal(100013m, snapshot.Quotation.TotalAmount);
    }

    [Fact]
    public void Long_multiline_descriptions_are_encoded_and_many_rows_are_not_truncated()
    {
        var snapshot = Snapshot() with { Items = Enumerable.Range(1, 40).Select(i =>
            new QuotationChargeResponse(i, "Adjustment", $"Dòng {i}: " + new string('Á', 200) + "\n<&>", 1, 100, 100, i)).ToArray() };
        var email = QuotationEmailTemplate.Render(snapshot, new("https://example.invalid/quotation-response?token=test-only"));
        var content = email with { HtmlBody = QuotationSheetTemplate.Body(new(snapshot.Quotation.QuotationNumber, snapshot.Quotation.VersionNumber, snapshot.Quotation.ValidUntil, snapshot.Quotation.TotalAmount, snapshot.Items.OrderBy(i=>i.SequenceNumber).Select(i=>new QuotationPublicLine(i.Description,i.Quantity,i.UnitPrice,i.Amount)).ToArray(),false,""){CustomerName=snapshot.Quotation.CustomerName,RequestCode=snapshot.Quotation.RequestCode}) };
        Assert.Contains(System.Net.WebUtility.HtmlEncode("Dòng 40:"), content.HtmlBody);
        Assert.Contains("&lt;&amp;&gt;", content.HtmlBody);
        Assert.Contains("overflow-wrap:anywhere", content.HtmlBody);
        Assert.Equal(40, System.Text.RegularExpressions.Regex.Matches(content.HtmlBody, "<tr><td").Count);
    }

    [Fact]
    public void Fixed_template_encodes_untrusted_content_and_only_links_to_review()
    {
        var snapshot = Snapshot();
        var content = QuotationEmailTemplate.Render(snapshot, new("https://example.invalid/reply?token=test-only&version=3"));
        Assert.DoesNotContain("<script>", content.HtmlBody); Assert.DoesNotContain("<img src=x", content.HtmlBody);
        Assert.Contains("alt=\"Logo UTC2\"", content.HtmlBody);
        Assert.Contains("data:image/png;base64,", content.HtmlBody);
        Assert.Contains("&lt;script&gt;", content.HtmlBody); Assert.Contains("&amp;version=3", content.HtmlBody);
        Assert.Contains("10/01/2030 10:15", content.HtmlBody); Assert.Contains("13", content.HtmlBody);
        Assert.DoesNotContain("<table", content.HtmlBody);
        Assert.Contains("chỉ để xem", content.HtmlBody); Assert.DoesNotContain("action=ACCEPTED", content.HtmlBody);
        Assert.Equal("Sent", snapshot.Quotation.Status); Assert.Null(snapshot.CustomerResponse);
    }
    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("/relative/path")]
    [InlineData("https://name:password@example.invalid/reply")]
    [InlineData("https://example.invalid/reply#token=hidden")]
    public void Non_http_or_relative_links_are_rejected(string link)
        => Assert.Throws<ArgumentException>(() => QuotationEmailTemplate.Render(Snapshot(), new(link, UriKind.RelativeOrAbsolute)));

    [Fact]
    public void Template_orders_persisted_lines_and_preserves_persisted_amounts()
    {
        var snapshot = Snapshot() with { Items = [
            new(2, "Weight", "SECOND", 1, 2, 2, 2),
            new(1, "Weight", "FIRST", .125m, 100m, 13m, 1)] };
        var content = new QuotationEmailContent("", QuotationSheetTemplate.Body(new("QUO-test",1,snapshot.Quotation.ValidUntil,15,snapshot.Items.OrderBy(i=>i.SequenceNumber).Select(i=>new QuotationPublicLine(i.Description,i.Quantity,i.UnitPrice,i.Amount)).ToArray(),false,"")));
        Assert.True(content.HtmlBody.IndexOf("FIRST", StringComparison.Ordinal) < content.HtmlBody.IndexOf("SECOND", StringComparison.Ordinal));
        Assert.Contains("13", content.HtmlBody);
        Assert.DoesNotContain("customer@example.invalid", content.HtmlBody);
        Assert.DoesNotContain("0901234567", content.HtmlBody);
    }
}
