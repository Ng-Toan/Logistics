using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Logistics.Application.Contracts;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Domain.Enums;
using Microsoft.EntityFrameworkCore;
namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    [Theory]
    [InlineData(4999,null,false)]
    [InlineData(5000,null,true)]
    [InlineData(5000,1,false)]
    [InlineData(1000000000,null,true)]
    [InlineData(1000000001,null,false)]
    public void FinalPaymentAmountMatchesVnPaySandboxRange(int whole,int? partial,bool allowed)
        => Assert.Equal(allowed,FinalPaymentGateway.SupportsAmount(whole+(partial??0)/100m));
    [Log31Fact]
    public async Task FinalCollectionHttpChecksRoleCompletionRollbackConcurrencyAndCommandReplay()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);
        var root=await RequestFor(f,trip);
        await using var app=new TripExecutionApiFactory();
        var mail=new MailTransport();
        using var mailApp=app.WithWebHostBuilder(b=>b.ConfigureTestServices(services=>{
            services.AddSingleton<IContractEmailTransport>(mail);
            services.PostConfigure<ContractEmailOptions>(o=>{o.Enabled=true;o.PaymentPublicOrigin="https://example.invalid";});
        }));
        using var http=mailApp.CreateClient();
        var path=$"/api/admin/final-payments/{root}/manual";
        var before=await Progress(f,root);
        var key=Guid.NewGuid();
        object Input(Logistics.Contracts.TransportRequests.RequestFulfillment e)=>new{commandId=key,contractId=e.CurrentContractId,rootRowVersion=e.RootRowVersion,e.Basis};
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.DriverAccount));
        Assert.Equal(HttpStatusCode.Forbidden,(await http.PostAsJsonAsync(path,Input(before))).StatusCode);
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.Admin));
        Assert.Equal(HttpStatusCode.Conflict,(await http.PostAsJsonAsync(path,Input(before))).StatusCode);
        f.Clock.Now=f.Day.AddHours(2);
        await FulfillmentRun(f,trip,10);await CloseOperationally(f,trip);
        var ready=await Progress(f,root);Assert.True(ready.CanAssessFinalCollection);
        var tooSmall = new FinalPaymentGateway(f.Db, new RequestFulfillmentService(f.Db,f.Clock),
            Options.Create(new VnPayOptions
            {
                TmnCode="FIXTURE", HashSecret=Guid.NewGuid().ToString("N"),
                PaymentUrl="https://example.invalid/pay", QueryUrl="https://example.invalid/query",
                ReturnUrl="https://example.invalid/return", QueryIpAddress="127.0.0.1"
            }), null!, null!, f.Clock);
        var onlineGrant = new FinalPaymentGateway.Grant(root,ready.CurrentContractId!.Value,f.Admin);
        var amountError = await Assert.ThrowsAsync<Logistics.Application.Common.Exceptions.ConflictException>(
            () => tooSmall.Begin(onlineGrant,"127.0.0.1",default));
        Assert.Contains("5.000",amountError.Message);
        Assert.False(await f.Db.PaymentTransactions.AnyAsync(p=>p.ContractId==ready.CurrentContractId&&p.Purpose==PaymentPurpose.FinalPayment));
        var command=Input(ready);
        var detail=await http.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/admin/final-payments/{root}");
        Assert.Contains("5.000",detail.GetProperty("emailBlockedReason").GetString()!);
        using var email=await http.PostAsJsonAsync($"/api/admin/final-payments/{root}/email",command);
        Assert.Equal(HttpStatusCode.Conflict,email.StatusCode);
        Assert.Contains("5.000",await email.Content.ReadAsStringAsync());
        Assert.Empty(mail.Sent);
        var afterEmail=await http.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/admin/final-payments/{root}");
        Assert.Empty(afterEmail.GetProperty("emails").EnumerateArray());
        await f.Sql("CREATE FUNCTION reject_close() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN IF NEW.action=''REQUEST_CLOSED_AFTER_PAYMENT'' THEN RAISE EXCEPTION ''test rollback''; END IF; RETURN NEW; END'; CREATE TRIGGER test_close BEFORE INSERT ON audit_logs FOR EACH ROW EXECUTE FUNCTION reject_close()");
        Assert.False((await http.PostAsJsonAsync(path,command)).IsSuccessStatusCode);
        Assert.False(await f.Db.PaymentTransactions.AnyAsync(p=>p.CommandId==key));
        Assert.False(await f.Db.AuditLogs.AnyAsync(a=>a.EntityId==ready.CurrentContractId&&a.Action=="FINAL_PAYMENT_MANUAL_CONFIRMED"));
        Assert.Equal("COMPLETED",(await Progress(f,root)).RootStatus);
        await f.Sql("DROP TRIGGER test_close ON audit_logs");
        // The database allows exactly one ADMIN account. Use two independent authenticated clients and command IDs.
        using var other=app.CreateClient();other.DefaultRequestHeaders.Authorization=new("Bearer",await app.TokenAsync(f.Admin));
        var second=Guid.NewGuid();var otherCommand=new{commandId=second,contractId=ready.CurrentContractId,rootRowVersion=ready.RootRowVersion,ready.Basis};
        var results=await Task.WhenAll(http.PostAsJsonAsync(path,command),other.PostAsJsonAsync(path,otherCommand));
        Assert.Single(results,r=>r.StatusCode==HttpStatusCode.NoContent);Assert.Single(results,r=>r.StatusCode==HttpStatusCode.Conflict);
        var firstWon=results[0].IsSuccessStatusCode;
        var replay=firstWon?await http.PostAsJsonAsync(path,command):await other.PostAsJsonAsync(path,otherCommand);
        Assert.Equal(HttpStatusCode.NoContent,replay.StatusCode);
        Assert.Equal("CLOSED",(await Progress(f,root)).RootStatus);
        var payment=await f.Db.PaymentTransactions.AsNoTracking().SingleAsync(p=>p.ContractId==ready.CurrentContractId&&p.Purpose==PaymentPurpose.FinalPayment);
        Assert.Null(payment.ProviderReference);Assert.Equal(f.Admin,payment.ConfirmedByAccountId);
        Assert.Equal("MANUAL",payment.Provider);
        Assert.Equal(HttpStatusCode.OK,(await http.GetAsync($"/api/admin/final-payments/{root}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await http.GetAsync("/api/admin/final-payments?state=paid")).StatusCode);
    }
    [Log31Fact]
    public async Task FinalGatewayReusesPendingAndAcceptsOnlyOneSignedExactReceipt()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10,contractTotal:20_000m);
        var root=await RequestFor(f,trip);
        f.Clock.Now=f.Day.AddHours(2);
        await FulfillmentRun(f,trip,10);await CloseOperationally(f,trip);
        var ready=await Progress(f,root);
        var options=Options.Create(new VnPayOptions{TmnCode="FIXTURE",HashSecret=Guid.NewGuid().ToString("N"),
            PaymentUrl="https://example.invalid/pay",QueryUrl="https://example.invalid/query",
            ReturnUrl="https://example.invalid/return",QueryIpAddress="127.0.0.1"});
        var gateway=new FinalPaymentGateway(f.Db,new RequestFulfillmentService(f.Db,f.Clock),options,null!,null!,f.Clock);
        var grant=new FinalPaymentGateway.Grant(root,ready.CurrentContractId!.Value,f.Admin);
        var url=await gateway.Begin(grant,"127.0.0.1",default);
        Assert.Equal(url,await gateway.Begin(grant,"127.0.0.1",default));
        var p=await f.Db.PaymentTransactions.AsNoTracking().SingleAsync(x=>x.ContractId==grant.Contract&&x.Purpose==PaymentPurpose.FinalPayment);
        var fields=new Dictionary<string,string>{["vnp_TmnCode"]="FIXTURE",["vnp_TxnRef"]=p.MerchantReference!,
            ["vnp_Amount"]="1",["vnp_ResponseCode"]="00",["vnp_TransactionStatus"]="00",["vnp_TransactionNo"]="fixture-payment",
            ["vnp_PayDate"]=VnPayProtocol.GatewayTime(f.Clock.GetUtcNow())};
        void Sign()=>fields["vnp_SecureHash"]=VnPayProtocol.Sign(VnPayProtocol.Canonical(fields),options.Value.HashSecret);
        Assert.Equal("97",(await gateway.Apply(fields,false,default)).RspCode);
        Sign();Assert.Equal("04",(await gateway.Apply(fields,false,default)).RspCode);
        Assert.Equal("COMPLETED",(await Progress(f,root)).RootStatus);
        fields["vnp_Amount"]=((long)(p.ExpectedAmount*100)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Sign();Assert.Equal("00",(await gateway.Apply(fields,false,default)).RspCode);
        Assert.Equal("02",(await gateway.Apply(fields,false,default)).RspCode);
        Assert.Equal("CLOSED",(await Progress(f,root)).RootStatus);
        Assert.Equal(1,await f.Db.PaymentTransactions.CountAsync(x=>x.ContractId==grant.Contract&&x.Purpose==PaymentPurpose.FinalPayment&&x.Status==PaymentStatus.Success));
    }
    private sealed class LoopbackFixtureIp : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, proceed) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Loopback;
                await proceed();
            });
            next(app);
        };
    }
    private sealed class MailTransport : IContractEmailTransport
    {
        public readonly List<ContractEmailPayload> Sent=[];
        public Task<ContractTransportResult> SendAsync(ContractEmailPayload payload,string link,CancellationToken ct)
        {
            Assert.StartsWith("https://example.invalid/final-payment?token=",link);
            Sent.Add(payload);
            return Task.FromResult(Sent.Count==1?new ContractTransportResult("FAILED","TEST_FAILURE"):new ContractTransportResult("SENT",null));
        }
    }
    private sealed class TestLinkProtector : IContractEmailProtector
    {
        public string Protect(string value)=>Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value));
        public string Unprotect(string value)=>System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(value));
    }
    [Log31Fact]
    public async Task FinalCollectionEmailFreezesStoredPdfAndRecipientRecordsFailureAndResend()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10,officialPdf:true,contractTotal:20_000m);var root=await RequestFor(f,trip);
        f.Clock.Now=f.Day.AddHours(2);await FulfillmentRun(f,trip,10);await CloseOperationally(f,trip);
        var e=await Progress(f,root);var id=e.CurrentContractId!.Value;
        var customer=await f.Db.Contracts.Where(c=>c.Id==id).Select(c=>c.Request.Customer).SingleAsync();
        customer.EmailVerifiedAt??=f.Clock.Now;await f.Db.SaveChangesAsync();
        var mail=new MailTransport();
        await using var factory=new TripExecutionApiFactory();
        using var app=factory.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{
            s.AddSingleton<IStartupFilter,LoopbackFixtureIp>();s.AddSingleton<IContractEmailTransport>(mail);s.AddSingleton<IContractEmailProtector,TestLinkProtector>();
            s.PostConfigure<VnPayOptions>(o=>{
                o.TmnCode="FIXTURE";o.HashSecret=Guid.NewGuid().ToString("N");
                o.PaymentUrl="https://example.invalid/pay";o.QueryUrl="https://example.invalid/query";
                o.ReturnUrl="https://example.invalid/deposit/return";o.QueryIpAddress="127.0.0.1";
            });
            s.PostConfigure<ContractEmailOptions>(o=>{o.Enabled=true;o.PaymentPublicOrigin="https://example.invalid";});
        }));
        using var client=app.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",await factory.TokenAsync(f.Admin));
        using var customerClient=app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions{AllowAutoRedirect=false});
        var url=$"/api/admin/final-payments/{root}/email";
        var detail=await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/admin/final-payments/{root}");
        Assert.True(detail.GetProperty("canSendEmail").GetBoolean());
        Assert.True(detail.GetProperty("depositPaid").GetDecimal()>0);
        var protector=new TestLinkProtector();var grant=new FinalPaymentGateway.Grant(root,id,f.Admin);
        var link="/final-payment?token="+Uri.EscapeDataString(protector.Protect("LOG34:"+System.Text.Json.JsonSerializer.Serialize(grant)));
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync("/final-payment?token=malformed")).StatusCode);
        var page=await customerClient.GetStringAsync(link);Assert.Contains("Thanh toán phần còn lại",page);Assert.Contains("__RequestVerificationToken",page);
        Assert.Equal(HttpStatusCode.BadRequest,(await client.PostAsync("/final-payment/start",new FormUrlEncodedContent(new Dictionary<string,string>{{"token","invalid"}}))).StatusCode);
        Assert.False(await f.Db.PaymentTransactions.AnyAsync(p=>p.ContractId==id&&p.Purpose==PaymentPurpose.FinalPayment));
        object Input(Guid key)=>new{commandId=key,contractId=id,e.RootRowVersion,e.Basis};
        var key=Guid.NewGuid();
        Assert.Equal(HttpStatusCode.BadGateway,(await client.PostAsJsonAsync(url,Input(key))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await client.PostAsJsonAsync(url,Input(key))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,(await client.PostAsJsonAsync(url,Input(Guid.NewGuid()))).StatusCode);
        Assert.Equal(2,mail.Sent.Count);
        Assert.All(mail.Sent,p=>{Assert.Equal(customer.Email,p.Recipient);Assert.Equal("LOG34-fixture",Assert.Single(p.Files).StorageKey);});
        Assert.Equal("COMPLETED",(await Progress(f,root)).RootStatus);
        Assert.False(await f.Db.PaymentTransactions.AnyAsync(p=>p.ContractId==id&&p.Purpose==PaymentPurpose.FinalPayment));
        var form=System.Text.RegularExpressions.Regex.Match(page,"name=\"__RequestVerificationToken\" value=\"([^\"]+)\"");
        using var checkout=await customerClient.PostAsync("/final-payment/start",new FormUrlEncodedContent(new Dictionary<string,string>{
            ["token"]=protector.Protect("LOG34:"+System.Text.Json.JsonSerializer.Serialize(grant)),
            ["__RequestVerificationToken"]=WebUtility.HtmlDecode(form.Groups[1].Value)
        }));
        Assert.Equal(HttpStatusCode.Redirect,checkout.StatusCode);
        var fields=Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(checkout.Headers.Location!.Query)
            .Where(x=>x.Key!="vnp_SecureHash").ToDictionary(x=>x.Key,x=>x.Value.ToString());
        var provider=app.Services.GetRequiredService<IOptions<VnPayOptions>>().Value;
        fields["vnp_ResponseCode"]="00";fields["vnp_TransactionStatus"]="00";
        fields["vnp_SecureHash"]=VnPayProtocol.Sign(VnPayProtocol.Canonical(fields),provider.HashSecret);
        var returned=await customerClient.GetAsync("/deposit/return?"+VnPayProtocol.Canonical(fields)+"&vnp_SecureHash="+fields["vnp_SecureHash"]);
        Assert.Equal(HttpStatusCode.OK,returned.StatusCode);
        Assert.Equal("COMPLETED",(await Progress(f,root)).RootStatus);
        Assert.Single(await f.Db.PaymentTransactions.AsNoTracking().Where(p=>p.ContractId==id&&p.Purpose==PaymentPurpose.FinalPayment&&p.Status==PaymentStatus.Pending).ToListAsync());
    }
    private sealed class QueryStub : HttpMessageHandler
    {
        public Dictionary<string,string> Answer=new();
        public int Calls;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Calls++;Assert.Equal("example.invalid",request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(Status)
            {
                Content = Status == HttpStatusCode.Forbidden
                    ? new StringContent("<title>Forbidden</title>", System.Text.Encoding.UTF8, "text/html")
                    : JsonContent.Create(Answer)
            });
        }
    }

    [Log31Fact]
    public async Task FinalManualAllowsPendingAfter403And99AndKeepsLateProviderCollectionSeparate()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        var (root, ready) = await CompleteFinalPaymentFixture(f);
        var opt = FinalVnPayFixtureOptions();
        var stub = new QueryStub();
        var mail = new MailTransport();
        using var queryHttp = new HttpClient(stub);
        await using var factory = new TripExecutionApiFactory();
        using var app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            ConfigureFinalGateway(s, opt, queryHttp, f.Clock);
            s.AddSingleton<IContractEmailTransport>(mail);
            s.PostConfigure<ContractEmailOptions>(o => { o.Enabled = true; o.PaymentPublicOrigin = "https://example.invalid"; });
        }));
        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new("Bearer", await factory.TokenAsync(f.Admin));
        using var customer = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var gateway = new FinalPaymentGateway(f.Db, new RequestFulfillmentService(f.Db, f.Clock), Options.Create(opt),
            new VnPayQueryClient(queryHttp, Options.Create(opt), f.Clock), new TestLinkProtector(), f.Clock);
        var grant = new FinalPaymentGateway.Grant(root, ready.CurrentContractId!.Value, f.Admin);
        var customerAccount = await f.Db.Contracts.Where(c => c.Id == grant.Contract).Select(c => c.Request.Customer).SingleAsync();
        customerAccount.EmailVerifiedAt ??= f.Clock.Now;
        await f.Db.SaveChangesAsync();
        var token = gateway.LinkToken(grant);
        var link = "/final-payment?token=" + Uri.EscapeDataString(token);
        await gateway.Begin(grant, "127.0.0.1", default);
        var payment = await f.Db.PaymentTransactions.AsNoTracking().SingleAsync(p => p.ContractId == grant.Contract &&
            p.Purpose == PaymentPurpose.FinalPayment);
        var originalPage = await customer.GetStringAsync(link);
        Assert.Contains("Tiếp tục giao dịch VNPay", originalPage);
        var csrf = System.Text.RegularExpressions.Regex.Match(originalPage, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"");
        Assert.True(csrf.Success);

        f.Clock.Now = f.Clock.Now.AddHours(1);
        var detailUrl = $"/api/admin/final-payments/{root}";
        var initial = await admin.GetFromJsonAsync<System.Text.Json.JsonElement>(detailUrl);
        Assert.True(initial.GetProperty("canRecordManual").GetBoolean());
        Assert.True(initial.GetProperty("canCheckVnPay").GetBoolean());
        Assert.False(initial.GetProperty("canSendEmail").GetBoolean());
        Assert.Contains("PDF chính thức", initial.GetProperty("emailBlockedReason").GetString());
        Assert.Equal(payment.ExpectedAmount, initial.GetProperty("remaining").GetDecimal());
        Assert.Empty(initial.GetProperty("providerEvents").EnumerateArray());
        using var missingPdf = await admin.PostAsJsonAsync(detailUrl + "/email",
            new { commandId = Guid.NewGuid(), contractId = grant.Contract, ready.RootRowVersion, ready.Basis });
        Assert.Equal(HttpStatusCode.Conflict, missingPdf.StatusCode);
        Assert.Empty(mail.Sent);
        stub.Status = HttpStatusCode.Forbidden;
        using var forbidden = await admin.PostAsJsonAsync(detailUrl + "/reconcile", new { });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, forbidden.StatusCode);
        Assert.Contains("Không thể xác minh giao dịch với VNPay", await forbidden.Content.ReadAsStringAsync());
        stub.Status = HttpStatusCode.OK;
        stub.Answer["vnp_ResponseCode"] = "99";
        using var unknown = await admin.PostAsJsonAsync(detailUrl + "/reconcile", new { });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unknown.StatusCode);
        Assert.Contains("mã phản hồi 99", await unknown.Content.ReadAsStringAsync());
        await Assert.ThrowsAsync<Logistics.Application.Common.Exceptions.ConflictException>(
            () => gateway.Begin(grant, "127.0.0.1", default));
        Assert.Equal("COMPLETED", (await Progress(f, root)).RootStatus);

        var command = new { commandId = Guid.NewGuid(), contractId = grant.Contract, ready.RootRowVersion, ready.Basis };
        using var manual = await admin.PostAsJsonAsync(detailUrl + "/manual", command);
        Assert.Equal(HttpStatusCode.NoContent, manual.StatusCode);
        using var replay = await admin.PostAsJsonAsync(detailUrl + "/manual", command);
        Assert.Equal(HttpStatusCode.NoContent, replay.StatusCode);
        using var differentCommand = await admin.PostAsJsonAsync(detailUrl + "/manual",
            new { commandId = Guid.NewGuid(), contractId = grant.Contract, ready.RootRowVersion, ready.Basis });
        Assert.Equal(HttpStatusCode.Conflict, differentCommand.StatusCode);
        Assert.Equal(2, stub.Calls);
        var closed = await Progress(f, root);
        Assert.Equal("CLOSED", closed.RootStatus);
        var paidPage = await customer.GetStringAsync(link);
        Assert.Contains("Đã thanh toán.", paidPage);
        Assert.DoesNotContain("<form", paidPage);
        using var staleForm = await customer.PostAsync("/final-payment/start", new FormUrlEncodedContent(new Dictionary<string,string>
        {
            ["token"] = token, ["__RequestVerificationToken"] = WebUtility.HtmlDecode(csrf.Groups[1].Value)
        }));
        Assert.Equal(HttpStatusCode.Conflict, staleForm.StatusCode);
        Assert.Null(staleForm.Headers.Location);

        // The gateway reports a collection despite the app link being closed and its checkout window having elapsed.
        var paidAt = f.Clock.Now;
        var ipn = FinalProviderFields(payment, opt, paidAt);
        Assert.Equal("97", await PostFinalIpn(customer, ipn, opt, sign: false));
        var correctMinor = ipn["vnp_Amount"];
        ipn["vnp_Amount"] = "1";
        Assert.Equal("04", await PostFinalIpn(customer, ipn, opt));
        ipn["vnp_Amount"] = correctMinor;
        Assert.Equal("00", await PostFinalIpn(customer, ipn, opt));
        Assert.Equal("02", await PostFinalIpn(customer, ipn, opt));
        stub.Answer = FinalProviderFields(payment, opt, paidAt);
        SignFinalQuery(stub.Answer, opt);
        using var reconciled = await admin.PostAsJsonAsync(detailUrl + "/reconcile", new { });
        Assert.Equal(HttpStatusCode.NoContent, reconciled.StatusCode);
        using var repeatedReconcile = await admin.PostAsJsonAsync(detailUrl + "/reconcile", new { });
        Assert.Equal(HttpStatusCode.NoContent, repeatedReconcile.StatusCode);

        var latest = await admin.GetFromJsonAsync<System.Text.Json.JsonElement>(detailUrl);
        var providerEvents = latest.GetProperty("providerEvents").EnumerateArray().ToArray();
        Assert.Equal(2, providerEvents.Length);
        Assert.Equal(new[] { "IPN", "QueryDR" }, providerEvents.Select(x => x.GetProperty("source").GetString()).Order());
        Assert.All(providerEvents, e =>
        {
            Assert.True(e.GetProperty("providerCollected").GetBoolean());
            Assert.Equal("fixture-payment", e.GetProperty("providerReference").GetString());
            Assert.Equal(payment.ExpectedAmount, e.GetProperty("amount").GetDecimal());
            Assert.Equal(paidAt, e.GetProperty("providerPaidAt").GetDateTimeOffset());
        });
        Assert.False(latest.GetProperty("canRecordManual").GetBoolean());
        Assert.False(latest.GetProperty("canSendEmail").GetBoolean());
        Assert.Equal(0m, latest.GetProperty("remaining").GetDecimal());
        Assert.Equal(closed.RootRowVersion, (await Progress(f, root)).RootRowVersion);
        var ledger = await f.Db.PaymentTransactions.AsNoTracking().Where(p => p.ContractId == grant.Contract).ToListAsync();
        var receipt = Assert.Single(ledger, p => p.Purpose == PaymentPurpose.FinalPayment && p.Status == PaymentStatus.Success);
        Assert.Equal("MANUAL", receipt.Provider);
        Assert.Equal(f.Admin, receipt.ConfirmedByAccountId);
        Assert.Equal(command.commandId, receipt.CommandId);
        Assert.Null(receipt.ProviderReference);
        Assert.NotNull(receipt.PaidAt);
        var attempt = Assert.Single(ledger, p => p.Id == payment.Id);
        Assert.Equal(PaymentStatus.Pending, attempt.Status);
        Assert.Null(attempt.PaidAmount);
        Assert.Equal(20_000m, ledger.Where(p => p.Status == PaymentStatus.Success).Sum(p => p.PaidAmount));
        Assert.Equal(1, await f.Db.AuditLogs.CountAsync(a => a.EntityId == grant.Contract && a.Action == "FINAL_PAYMENT_MANUAL_CONFIRMED"));
        Assert.Equal(2, await f.Db.PaymentCallbackLogs.CountAsync(l => l.PaymentTransactionId == payment.Id && l.IsSignatureValid));
    }

    [Log31Fact]
    public Task FinalVerifiedGatewayResultBeforeManualWins() => FinalGatewayBeforeManual(terminalFailure: false);

    [Log31Fact]
    public Task FinalSignedQueryRecoversMissingIpnBeforeManual() => FinalGatewayBeforeManual(terminalFailure: false, recoverWithQuery: true);

    [Log31Fact]
    public Task FinalTerminalQueryBeforeManualAndLaterCaptureKeepsProviderEvidence() => FinalGatewayBeforeManual(terminalFailure: true);

    private async Task FinalGatewayBeforeManual(bool terminalFailure, bool recoverWithQuery = false)
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        var (root, ready) = await CompleteFinalPaymentFixture(f);
        var opt = FinalVnPayFixtureOptions();
        var stub = new QueryStub();
        using var queryHttp = new HttpClient(stub);
        var gateway = new FinalPaymentGateway(f.Db, new RequestFulfillmentService(f.Db, f.Clock), Options.Create(opt),
            new VnPayQueryClient(queryHttp, Options.Create(opt), f.Clock), null!, f.Clock);
        var grant = new FinalPaymentGateway.Grant(root, ready.CurrentContractId!.Value, f.Admin);
        await gateway.Begin(grant, "127.0.0.1", default);
        var payment = await f.Db.PaymentTransactions.AsNoTracking().SingleAsync(p => p.ContractId == grant.Contract &&
            p.Purpose == PaymentPurpose.FinalPayment);
        var ipn = FinalProviderFields(payment, opt, f.Clock.Now);
        await using var factory = new TripExecutionApiFactory();
        using var app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => ConfigureFinalGateway(s, opt, queryHttp, f.Clock)));
        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new("Bearer", await factory.TokenAsync(f.Admin));
        var url = $"/api/admin/final-payments/{root}";
        var command = new { commandId = Guid.NewGuid(), contractId = grant.Contract, ready.RootRowVersion, ready.Basis };
        if (terminalFailure)
        {
            f.Clock.Now = f.Clock.Now.AddHours(1);
            stub.Answer = new(ipn) { ["vnp_TransactionStatus"] = "02" };
            SignFinalQuery(stub.Answer, opt); // Optional vnp_Command omitted.
            using var result = await admin.PostAsJsonAsync(url + "/reconcile", new { });
            Assert.Equal(HttpStatusCode.NoContent, result.StatusCode);
            Assert.Equal(PaymentStatus.Failed, await f.Db.PaymentTransactions.Where(p => p.Id == payment.Id).Select(p => p.Status).SingleAsync());
            using var written = await admin.PostAsJsonAsync(url + "/manual", command);
            Assert.Equal(HttpStatusCode.NoContent, written.StatusCode);
            Assert.Equal("00", await PostFinalIpn(admin, ipn, opt));
            Assert.True(Assert.Single(await gateway.ReadManualSettlementEvents(grant.Contract, default)).ProviderCollected);
        }
        else
        {
            stub.Answer = new(ipn) { ["vnp_TransactionStatus"] = "01" };
            SignFinalQuery(stub.Answer, opt);
            using var notTerminal = await admin.PostAsJsonAsync(url + "/reconcile", new { });
            Assert.Equal(HttpStatusCode.Conflict, notTerminal.StatusCode);
            Assert.Equal("COMPLETED", (await Progress(f, root)).RootStatus);
            if (recoverWithQuery)
            {
                stub.Answer = new(ipn);
                SignFinalQuery(stub.Answer, opt);
                using var recovered = await admin.PostAsJsonAsync(url + "/reconcile", new { });
                Assert.Equal(HttpStatusCode.NoContent, recovered.StatusCode);
                Assert.True(await f.Db.PaymentCallbackLogs.AnyAsync(l => l.PaymentTransactionId == payment.Id &&
                    l.CallbackType == PaymentCallbackType.QueryDr && l.IsSignatureValid));
            }
            else
                Assert.Equal("00", await PostFinalIpn(admin, ipn, opt));
            using var written = await admin.PostAsJsonAsync(url + "/manual", command);
            Assert.Equal(HttpStatusCode.Conflict, written.StatusCode);
            Assert.Equal("02", await PostFinalIpn(admin, ipn, opt));
            Assert.Empty(await gateway.ReadManualSettlementEvents(grant.Contract, default));
        }
        Assert.Equal(recoverWithQuery ? 2 : 1, stub.Calls);
        Assert.Equal("CLOSED", (await Progress(f, root)).RootStatus);
        var receipt = await f.Db.PaymentTransactions.AsNoTracking().SingleAsync(p => p.ContractId == grant.Contract &&
            p.Purpose == PaymentPurpose.FinalPayment && p.Status == PaymentStatus.Success);
        Assert.Equal(terminalFailure ? "MANUAL" : "VNPAY_SANDBOX", receipt.Provider);
    }

    [Log31Fact]
    public async Task FinalManualAndIpnRaceKeepsOneSettlementAndRecordsAdditionalProviderCapture()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        var (root, ready) = await CompleteFinalPaymentFixture(f);
        var opt = FinalVnPayFixtureOptions();
        var stub = new QueryStub();
        using var queryHttp = new HttpClient(stub);
        var gateway = new FinalPaymentGateway(f.Db, new RequestFulfillmentService(f.Db, f.Clock), Options.Create(opt), null!, null!, f.Clock);
        var contract = ready.CurrentContractId!.Value;
        await gateway.Begin(new(root, contract, f.Admin), "127.0.0.1", default);
        var payment = await f.Db.PaymentTransactions.AsNoTracking().SingleAsync(p => p.ContractId == contract &&
            p.Purpose == PaymentPurpose.FinalPayment);
        var ipn = FinalProviderFields(payment, opt, f.Clock.Now);
        await using var factory = new TripExecutionApiFactory();
        using var app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => ConfigureFinalGateway(s, opt, queryHttp, f.Clock)));
        using var admin = app.CreateClient();
        using var callback = app.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new("Bearer", await factory.TokenAsync(f.Admin));
        var command = new { commandId = Guid.NewGuid(), contractId = contract, ready.RootRowVersion, ready.Basis };
        var manualTask = admin.PostAsJsonAsync($"/api/admin/final-payments/{root}/manual", command);
        var ipnTask = PostFinalIpn(callback, ipn, opt);
        await Task.WhenAll(manualTask, ipnTask);
        using var manual = await manualTask;
        Assert.Equal("00", await ipnTask);
        var receipt = await f.Db.PaymentTransactions.AsNoTracking().SingleAsync(p => p.ContractId == contract &&
            p.Purpose == PaymentPurpose.FinalPayment && p.Status == PaymentStatus.Success);
        var events = await gateway.ReadManualSettlementEvents(contract, default);
        if (receipt.Provider == "MANUAL")
        {
            Assert.Equal(HttpStatusCode.NoContent, manual.StatusCode);
            Assert.True(Assert.Single(events).ProviderCollected);
        }
        else
        {
            Assert.Equal("VNPAY_SANDBOX", receipt.Provider);
            Assert.Equal(HttpStatusCode.Conflict, manual.StatusCode);
            Assert.Empty(events);
        }
        Assert.Equal(0, stub.Calls);
        Assert.Equal("CLOSED", (await Progress(f, root)).RootStatus);
        Assert.Equal(20_000m, await gateway.Paid(contract, default));
        Assert.Equal("02", await PostFinalIpn(callback, ipn, opt));
    }

    private async Task<(long Root, Logistics.Contracts.TransportRequests.RequestFulfillment Ready)> CompleteFinalPaymentFixture(ReturnSourceFixture f)
    {
        var trip = await f.AssignAsync(f.Day.AddHours(2), manifestQuantity: 10, contractTotal: 20_000m);
        var root = await RequestFor(f, trip);
        f.Clock.Now = f.Day.AddHours(2);
        await FulfillmentRun(f, trip, 10);
        await CloseOperationally(f, trip);
        var ready = await Progress(f, root);
        Assert.True(ready.CanAssessFinalCollection);
        return (root, ready);
    }

    private static VnPayOptions FinalVnPayFixtureOptions() => new()
    {
        TmnCode = "FIXTURE", HashSecret = Guid.NewGuid().ToString("N"), PaymentUrl = "https://example.invalid/pay",
        QueryUrl = "https://example.invalid/query", ReturnUrl = "https://example.invalid/deposit/return", QueryIpAddress = "127.0.0.1"
    };

    private static void ConfigureFinalGateway(IServiceCollection services, VnPayOptions options, HttpClient queryHttp, TimeProvider clock)
    {
        services.AddSingleton(clock);
        services.AddSingleton(new VnPayQueryClient(queryHttp, Options.Create(options), clock));
        services.AddSingleton<IOptions<VnPayOptions>>(Options.Create(options));
        services.AddSingleton<IContractEmailProtector, TestLinkProtector>();
    }

    private static Dictionary<string,string> FinalProviderFields(Logistics.Domain.Entities.PaymentTransaction payment,
        VnPayOptions options, DateTimeOffset paidAt) => new()
    {
        ["vnp_TmnCode"] = options.TmnCode, ["vnp_TxnRef"] = payment.MerchantReference!,
        ["vnp_Amount"] = ((long)(payment.ExpectedAmount * 100)).ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["vnp_ResponseCode"] = "00", ["vnp_TransactionStatus"] = "00", ["vnp_TransactionNo"] = "fixture-payment",
        ["vnp_PayDate"] = VnPayProtocol.GatewayTime(paidAt)
    };

    private static void SignFinalQuery(Dictionary<string,string> data, VnPayOptions options)
    {
        data["vnp_ResponseId"] = "fixture-query";
        data["vnp_TransactionType"] = "01";
        var order = "ResponseId Command ResponseCode Message TmnCode TxnRef Amount BankCode PayDate TransactionNo TransactionType TransactionStatus OrderInfo PromotionCode PromotionAmount".Split(' ');
        data["vnp_SecureHash"] = VnPayProtocol.Sign(string.Join("|", order.Select(k => data.GetValueOrDefault("vnp_" + k) ?? "")), options.HashSecret);
    }

    private static async Task<string?> PostFinalIpn(HttpClient client, Dictionary<string,string> fields, VnPayOptions options, bool sign = true)
    {
        var body = VnPayProtocol.Canonical(fields);
        var hash = sign ? VnPayProtocol.Sign(body, options.HashSecret) : new string('0', 128);
        var response = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/deposit/vnpay/ipn?" + body + "&vnp_SecureHash=" + hash);
        return response.GetProperty("RspCode").GetString();
    }
}
