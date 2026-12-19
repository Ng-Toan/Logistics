using System.Net;
using System.Net.Http.Json;
using Logistics.Application.Contracts;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.Settings;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Dashboard;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.TestHost;

namespace Logistics.IntegrationTests.Settings;

public sealed class SettingsPreviewTests
{
    [Fact]
    public async Task ContractPreviewRendersARealReadablePdfWithEmptyOptionalDefaults() {
        var service=new Logistics.Infrastructure.Settings.SettingsPreviewService(new Logistics.Infrastructure.Contracts.ContractPdfRenderer(),TimeProvider.System);
        var bytes=await service.ContractAsync(new SystemSettingsData(),default);
        using var stream=new MemoryStream(bytes);
        using var document=PdfSharp.Pdf.IO.PdfReader.Open(stream,PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        Assert.True(bytes.Length>1000);Assert.True(document.PageCount>0);
        Assert.Contains("MẪU",document.Info.Title);
    }
    private sealed class Pdf:IContractPdfRenderer {
        public ContractSnapshotData? Data;public ContractTermsInput? Terms;public int Calls;
        public Task<byte[]> RenderAsync(string number,ContractSnapshotData data,ContractTermsInput terms,CancellationToken ct) {
            Calls++;Data=data;Terms=terms;Assert.Contains("MẪU",number);return Task.FromResult(System.Text.Encoding.ASCII.GetBytes("%PDF-1.7 test-only"));
        }
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task AdminPreviewUsesUnsavedDataWithoutAnyDatabaseWrites(bool contract) {
        using var root=DashboardReadServiceTests.Factory();var pdf=new Pdf();
        using var factory=root.WithWebHostBuilder(builder=>builder.ConfigureTestServices(services=>{services.RemoveAll<IContractPdfRenderer>();services.AddSingleton<IContractPdfRenderer>(pdf);}));
        using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Services.GetRequiredService<Logistics.Application.Authentication.Abstractions.IJwtTokenService>().CreateAccessToken(root.Admin).Token);
        var values=new SystemSettingsData {CompanyName="Công ty xem thử <script>test</script>",CompanyAddress="Địa chỉ xem thử",DefaultDepositPercentage=25,DefaultLegalTerms="Điều khoản mẫu đang nhập để xem trước."};
        var response=await client.PostAsJsonAsync("/api/settings/preview/"+(contract?"contract-pdf":"quotation-html"),new SettingsPreviewRequest(values));
        Assert.Equal(HttpStatusCode.OK,response.StatusCode);Assert.True(response.Headers.CacheControl?.NoStore);
        if(contract) {Assert.Equal("application/pdf",response.Content.Headers.ContentType?.MediaType);Assert.Equal(25,pdf.Data!.Amounts.DepositPercentage);Assert.Equal(values.CompanyName,pdf.Terms!.IssuerName);Assert.Equal(values.DefaultLegalTerms,pdf.Terms.LegalTerms);}
        else {var html=await response.Content.ReadAsStringAsync();Assert.Contains("&lt;script&gt;",html);Assert.DoesNotContain("<script>",html);Assert.Contains("KHÔNG CÓ GIÁ TRỊ PHÁT HÀNH",html);Assert.Contains("Content-Security-Policy",html);}
        using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        Assert.Empty(db.SystemSettings);Assert.Empty(db.AuditLogs);Assert.Empty(db.Contracts);Assert.Empty(db.Quotations);Assert.Empty(db.EmailDeliveryLogs);
    }
    [Theory][InlineData("anonymous",401)][InlineData("driver",403)][InlineData("staff",403)][InlineData("password-change",403)]
    public async Task PreviewEndpointsRequireAdminAccessToken(string role,int status) {
        using var factory=DashboardReadServiceTests.Factory();using var client=factory.CreateClient();
        if(role=="driver")client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Driver));
        if(role=="password-change")client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.TemporaryDriver,true));
        if(role=="staff") {using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            var staff=new Account {Id=78,Username="preview-staff",Role=AccountRole.Staff,MustChangePassword=false,PasswordHash="test-only"};db.Accounts.Add(staff);await db.SaveChangesAsync();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(staff));}
        foreach(var kind in new[]{"contract-pdf","quotation-html"})Assert.Equal(status,(int)(await client.PostAsJsonAsync("/api/settings/preview/"+kind,new SettingsPreviewRequest(new()))).StatusCode);
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task InvalidPreviewIsRejectedBeforeRendererAndDoesNotChangeAnything(bool contract) {
        using var root=DashboardReadServiceTests.Factory();var pdf=new Pdf();
        using var factory=root.WithWebHostBuilder(builder=>builder.ConfigureTestServices(services=>{services.RemoveAll<IContractPdfRenderer>();services.AddSingleton<IContractPdfRenderer>(pdf);}));
        using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Services.GetRequiredService<Logistics.Application.Authentication.Abstractions.IJwtTokenService>().CreateAccessToken(root.Admin).Token);
        foreach(var input in new SystemSettingsData[] {new(){CompanyName="123123"},new(){GpsUpdateIntervalSeconds=60,GpsStaleSeconds=90},new(){LogoBytes=[1,2,3],LogoContentType="image/png"},new(){LogoBytes=[137,80,78,71,13,10,26,10],LogoContentType="image/png"},new(){LogoBytes=new byte[512*1024+1],LogoContentType="image/jpeg"}}) {
            var response=await client.PostAsJsonAsync("/api/settings/preview/"+(contract?"contract-pdf":"quotation-html"),new SettingsPreviewRequest(input));Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
        }
        Assert.Equal(0,pdf.Calls);
    }
}
