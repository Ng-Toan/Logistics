using Logistics.Contracts.Contracts;
using Logistics.Infrastructure.Common;
using Logistics.Infrastructure.Contracts;
using MigraDoc.DocumentObjectModel;
using MigraDoc.Rendering;
using PdfSharp.Fonts;

namespace Logistics.UnitTests.Reports;

public sealed class LogisticsPdfFontResolverTests
{
    [Fact]
    public async Task EnsureRegistered_SupportsReportFirstAndContractFirstAndConcurrentRendering()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        LogisticsPdfFontResolver.EnsureRegistered();
        var firstResolver = GlobalFontSettings.FontResolver;
        Assert.NotNull(firstResolver);

        LogisticsPdfFontResolver.EnsureRegistered();
        Assert.Same(firstResolver, GlobalFontSettings.FontResolver);

        var renderer = new ContractPdfRenderer();
        var snapshot = BuildSampleSnapshot();
        var terms = new ContractTermsInput
        {
            CustomerRepresentative = "Nguyễn Văn A",
            CustomerTitle = "Giám đốc",
            IssuerRepresentative = "Trần Thị B",
            IssuerTitle = "Đại diện",
            LegalTerms = "Điều khoản tiếng Việt: Độc lập - Tự do - Hạnh phúc.",
            LegalTermsVersion = "v1",
            Notes = "Ghi chú báo cáo & hợp đồng."
        };

        var tasks = Enumerable.Range(0, 4).Select(async index =>
        {
            if (index % 2 == 0)
            {
                return await renderer.RenderAsync($"HD-{index}", snapshot, terms, CancellationToken.None);
            }

            return RenderReportSample($"Báo cáo tiếng Việt #{index} — Doanh thu & Thực thu");
        });

        var outputs = await Task.WhenAll(tasks);
        foreach (var pdf in outputs)
        {
            Assert.True(pdf.Length > 500);
            Assert.Equal((byte)'%', pdf[0]);
            Assert.Equal((byte)'P', pdf[1]);
            Assert.Equal((byte)'D', pdf[2]);
            Assert.Equal((byte)'F', pdf[3]);
        }
    }

    private static byte[] RenderReportSample(string title)
    {
        LogisticsPdfFontResolver.EnsureRegistered();
        var doc = new Document();
        doc.Styles[StyleNames.Normal]!.Font.Name = LogisticsPdfFontResolver.FontFamilyName;
        var section = doc.AddSection();
        var p = section.AddParagraph(title);
        p.Format.Font.Bold = true;
        section.AddParagraph("Nội dung có dấu: ă â đ ê ô ơ ư Ắ Ặ Ệ Ộ Ợ Ự.");
        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        using var ms = new MemoryStream();
        renderer.PdfDocument.Save(ms, false);
        return ms.ToArray();
    }

    private static ContractSnapshotData BuildSampleSnapshot()
    {
        var customer = new SnapshotParty(1, "Công ty ABC", "123 Lê Lợi, TP.HCM", "0312345678", "abc@example.com", "0901234567", "BUSINESS");
        var issuer = new SnapshotParty(null, "Logistics HCM", "502 Tô Ngọc Vân, TP.HCM", "0399999999", "ops@example.com", "0909876543", "BUSINESS");
        var amounts = new SnapshotAmounts(1_000_000m, 30m, 300_000m, 700_000m);
        return new ContractSnapshotData(
            1,
            10,
            20,
            1,
            customer,
            issuer,
            [new SnapshotStop(1, "PICKUP", 1, "123 Lê Lợi", 10.77m, 106.70m)],
            [new SnapshotCargo(1, "Hàng điện tử", 1, 1, 10, "Kiện")],
            [new SnapshotCharge("Cước vận chuyển", 1, 1_000_000m, 1_000_000m)],
            amounts,
            "Điều khoản pháp lý mẫu.",
            "v1");
    }
}
