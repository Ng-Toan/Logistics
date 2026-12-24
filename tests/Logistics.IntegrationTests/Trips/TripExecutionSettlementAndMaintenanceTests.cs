using Logistics.Application.Common.Exceptions;
using Logistics.Application.Contracts;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net;
using System.Text.Json;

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
    public async Task FinalManualBlocksLiveCheckoutAndAllowsExpiredAttemptWithLateReconciliation()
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

        var detailUrl = $"/api/admin/final-payments/{root}";
        var live = await admin.GetFromJsonAsync<System.Text.Json.JsonElement>(detailUrl);
        Assert.False(live.GetProperty("canRecordManual").GetBoolean());
        Assert.True(live.GetProperty("canCheckVnPay").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, live.GetProperty("outsidePaymentAttemptId").ValueKind);
        var withoutAttempt = new { commandId = Guid.NewGuid(), contractId = grant.Contract, ready.RootRowVersion, ready.Basis };
        using var blockedLive = await admin.PostAsJsonAsync(detailUrl + "/manual", withoutAttempt);
        Assert.Equal(HttpStatusCode.Conflict, blockedLive.StatusCode);
        Assert.Equal("COMPLETED", (await Progress(f, root)).RootStatus);

        f.Clock.Now = f.Clock.Now.AddHours(1);
        var initial = await admin.GetFromJsonAsync<System.Text.Json.JsonElement>(detailUrl);
        Assert.True(initial.GetProperty("canRecordManual").GetBoolean());
        Assert.Equal(payment.Id, initial.GetProperty("outsidePaymentAttemptId").GetInt64());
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

        using var staleAttempt = await admin.PostAsJsonAsync(detailUrl + "/manual", withoutAttempt);
        Assert.Equal(HttpStatusCode.Conflict, staleAttempt.StatusCode);
        var command = new { commandId = Guid.NewGuid(), contractId = grant.Contract, ready.RootRowVersion, ready.Basis,
            outsidePaymentAttemptId = payment.Id };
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
        var contracts = await admin.GetFromJsonAsync<Logistics.Contracts.Contracts.ContractPage>("/api/contracts?page=1");
        Assert.Equal(20_000m, Assert.Single(contracts!.Items, c => c.Id == grant.Contract).ValidPaidAmount);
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
            Assert.True(Assert.Single(await gateway.ReadManualSettlementEvents(grant.Contract!.Value, default)).ProviderCollected);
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
            Assert.Empty(await gateway.ReadManualSettlementEvents(grant.Contract!.Value, default));
        }
        Assert.Equal(recoverWithQuery ? 2 : 1, stub.Calls);
        Assert.Equal("CLOSED", (await Progress(f, root)).RootStatus);
        var receipt = await f.Db.PaymentTransactions.AsNoTracking().SingleAsync(p => p.ContractId == grant.Contract &&
            p.Purpose == PaymentPurpose.FinalPayment && p.Status == PaymentStatus.Success);
        Assert.Equal(terminalFailure ? "MANUAL" : "VNPAY_SANDBOX", receipt.Provider);
    }

    [Log31Fact]
    public async Task FinalManualCannotWinRaceWithLiveVnPayCheckout()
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
        Assert.Equal("VNPAY_SANDBOX", receipt.Provider);
        Assert.Equal(HttpStatusCode.Conflict, manual.StatusCode);
        Assert.Empty(await gateway.ReadManualSettlementEvents(contract, default));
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

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public Task FinalPaymentMigrationBootstrapsAndUpgradesWithoutChangingJournal() => VerifyForward("20261208_120000_LOG_34_final_payment.sql");

    [Log31Fact]
    public Task FulfillmentMaintenanceMigrationRunnerBootstrapsAndUpgradesAiHistoryWithoutChangingJournal() => VerifyForward("20261206_175907_LOG_33_fulfillment_maintenance.sql");

    private async Task VerifyForward(string migrationName)
    {
        await using var target=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        var catalog=new MigrationCatalog();
        var forward=Assert.Single(catalog.Scripts,s=>s.Name==migrationName);
        var prefix=catalog.Scripts.TakeWhile(s=>s.Name!=forward.Name).ToArray();
        var remaining=catalog.Scripts.Skip(prefix.Length).Select(s=>s.Name).ToArray();
        Assert.Equal(forward.Name,remaining[0]);
        var names=catalog.Scripts.Select(s=>s.Name).ToArray();
        Assert.Contains("20261208_185244_LOG_35_incident_reporting.sql",names);
        Assert.True(Array.IndexOf(names,"20261208_120000_LOG_34_final_payment.sql")
            < Array.IndexOf(names,"20261208_185244_LOG_35_incident_reporting.sql"));
        try
        {
            foreach(var upgrade in new[]{false,true})
            {
                // Same verified disposable target and schema reset as the other LOG-31 fixtures.
                // DROP DATABASE would wait for unrelated cluster-wide checkpoints during cleanup.
                Assert.Equal("test_log31_execution",await new NpgsqlCommand("SELECT current_database()",target).ExecuteScalarAsync());
                await new NpgsqlCommand("DROP SCHEMA IF EXISTS logistics_migrations CASCADE; DROP SCHEMA public CASCADE; CREATE SCHEMA public",target).ExecuteNonQueryAsync();
                var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
                    ["ConnectionStrings:DefaultConnection"]=Connection,["Migrations:ExpectedDatabase"]="test_log31_execution"}).Build();
                var old=new MigrationCatalog(prefix,catalog.ExpectedLegacySchemaHash);
                var initial=new DatabaseMigrationRunner(upgrade?old:catalog);initial.Run(config,MigrationOperation.Bootstrap);
                // Retain real AI history across the forward upgrade, not only empty tables.
                var conversation=Guid.NewGuid();var turn=Guid.NewGuid();
                await new NpgsqlCommand($"""
                    INSERT INTO accounts(username,password_hash,role,status,must_change_password)
                    VALUES ('maintenance-ai',repeat('x',60),'ADMIN','ACTIVE',false);
                    INSERT INTO ai_conversations(id,admin_id,title,version,created_at,updated_at)
                    SELECT '{conversation}',account_id,'Preserved AI history',1,now(),now() FROM accounts WHERE username='maintenance-ai';
                    INSERT INTO ai_turns(id,conversation_id,client_message_id,sequence,user_text,answer,status,invocations,created_at)
                    VALUES ('{turn}','{conversation}',gen_random_uuid(),1,'Fixture question','Fixture answer','Completed','[]',now());
                    """,target).ExecuteNonQueryAsync();
                async Task<string> AiHistory()=>(string)(await new NpgsqlCommand("SELECT jsonb_build_object('conversations',(SELECT jsonb_agg(to_jsonb(c) ORDER BY id) FROM ai_conversations c),'turns',(SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM ai_turns t))::text",target).ExecuteScalarAsync())!;
                var aiBefore=await AiHistory();
                var legacy=await TripExecutionSeed.CreateAsync(target);
                async Task<string> FinancialHistory()=>(string)(await new NpgsqlCommand($"""
                    SELECT jsonb_build_object('contracts',
                      (SELECT jsonb_agg(to_jsonb(c) ORDER BY contract_id) FROM contracts c WHERE request_id={legacy.Request}),
                      'payments',(SELECT jsonb_agg(jsonb_build_object('id',p.payment_transaction_id,'contract',p.contract_id,
                        'purpose',p.purpose,'provider',p.provider,'status',p.status,'expected',p.expected_amount,
                        'paid',p.paid_amount,'reference',p.provider_reference,'paidAt',p.paid_at) ORDER BY p.payment_transaction_id)
                        FROM payment_transactions p JOIN contracts c USING(contract_id) WHERE c.request_id={legacy.Request}))::text
                    """,target).ExecuteScalarAsync())!;
                var financialBefore=await FinancialHistory();
                async Task<string> Journal(int count)=>(string)(await new NpgsqlCommand($"SELECT jsonb_agg(to_jsonb(h) ORDER BY ordinal)::text FROM logistics_migrations.history h WHERE ordinal<{count}",target).ExecuteScalarAsync())!;
                var priorCount=upgrade?old.Scripts.Count:catalog.Scripts.Count;var prior=await Journal(priorCount);
                var runner=new DatabaseMigrationRunner(catalog);
                Assert.Equal(upgrade?remaining:Array.Empty<string>(),runner.Run(config,MigrationOperation.Status).Pending);
                runner.Run(config,MigrationOperation.Migrate);var status=runner.Run(config,MigrationOperation.Status);
                Assert.Equal("Managed",status.State);Assert.Empty(status.Pending);Assert.Equal(prior,await Journal(priorCount));
                await using(var journal=new NpgsqlCommand("SELECT script_name,sha256 FROM logistics_migrations.history ORDER BY ordinal",target))
                await using(var rows=await journal.ExecuteReaderAsync())
                {
                    foreach(var script in catalog.Scripts)
                    {
                        Assert.True(await rows.ReadAsync());Assert.Equal(script.Name,rows.GetString(0));Assert.Equal(script.Sha256,rows.GetString(1));
                    }
                    Assert.False(await rows.ReadAsync());
                }
                var complete=await Journal(catalog.Scripts.Count);runner.Run(config,MigrationOperation.Migrate);Assert.Equal(complete,await Journal(catalog.Scripts.Count));
                Assert.Equal(true,await new NpgsqlCommand("SELECT to_regclass('public.final_payment_emails') IS NOT NULL AND to_regclass('public.uq_final_pending') IS NOT NULL AND EXISTS(SELECT FROM information_schema.columns WHERE table_schema='public' AND table_name='payment_transactions' AND column_name='confirmed_by_account_id')",target).ExecuteScalarAsync());
                Assert.Equal(aiBefore,await AiHistory());
                Assert.Equal(financialBefore,await FinancialHistory());
                Assert.Equal(2L,await new NpgsqlCommand("SELECT count(*) FROM pg_constraint WHERE conrelid='public.payment_transactions'::regclass AND conname IN ('payment_transactions_confirmed_by_account_id_fkey','payment_transactions_collection_requested_by_fkey') AND contype='f' AND confdeltype='a'",target).ExecuteScalarAsync());
                Assert.Equal(true,await new NpgsqlCommand("""
                    SELECT to_regprocedure('public.log33_fulfillment_expected_status(jsonb,boolean)') IS NOT NULL
                    AND to_regclass('public.ai_conversation_cards') IS NOT NULL
                    AND to_regclass('public.ai_proposals') IS NOT NULL AND to_regclass('public.ai_draft_commands') IS NOT NULL
                    AND to_regclass('public.incident_updates') IS NOT NULL
                    AND EXISTS(SELECT 1 FROM information_schema.columns WHERE table_schema='public' AND table_name='incidents' AND column_name='creation_request_id')
                    AND EXISTS(SELECT 1 FROM pg_trigger WHERE tgrelid='public.incidents'::regclass AND NOT tgisinternal)
                    AND to_regclass('public.failed_trip_depot_arrivals') IS NOT NULL
                    AND to_regprocedure('public.log39_failed_endpoint(bigint,bigint)') IS NOT NULL
                    AND to_regprocedure('public.log39_empty_failed_trip(bigint,bigint)') IS NOT NULL
                    AND EXISTS(SELECT 1 FROM pg_trigger WHERE tgrelid='public.failed_trip_depot_arrivals'::regclass AND tgname='trg_log39_depot_arrival' AND NOT tgisinternal)
                    AND (SELECT count(*) FROM information_schema.columns WHERE table_schema='public' AND table_name='return_handovers' AND column_name IN('recorded_source','recorded_by_account_id','recorded_reason','recorded_at'))=4
                    AND EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='public.return_handovers'::regclass AND conname='return_handovers_recorded_by_account_id_fkey' AND confdeltype='r')
                    AND EXISTS(SELECT 1 FROM pg_trigger WHERE tgrelid='public.return_handovers'::regclass AND tgname='trg_log39_handover_recording' AND NOT tgisinternal)
                    """,target).ExecuteScalarAsync());
                output.WriteLine($"{forward.Name} {(upgrade?"Upgrade existing AI catalog":"Fresh bootstrap")}: Managed, Pending=[], ordered immutable journal/checksums, rerun unchanged; maintenance helper, AI data, LOG-34/35 retained; LOG-39 recovery table, endpoint and guards present.");
            }
        }
        finally{await new NpgsqlCommand("DROP SCHEMA IF EXISTS logistics_migrations CASCADE",target).ExecuteNonQueryAsync();}
    }

    private static async Task MaintenanceDriver(ReturnSourceFixture f)
    {
        var seed=await TripExecutionSeed.CreateAsync(f.Connection);f.DriverAccount=seed.DriverAccount;
        var vehicle=await f.Db.Drivers.AsNoTracking().Where(d=>d.Id==f.Driver).Select(d=>d.VehicleTypeId).SingleAsync();
        f.Driver=await f.Id($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES({seed.DriverAccount},{vehicle},'{seed.Code}-maintenance','Fixture driver','09{seed.DriverAccount:D8}','{seed.Code}-license','2031-01-01') RETURNING driver_id");
        var date=f.Day.ToOffset(TimeSpan.FromHours(7)).Date;
        await f.Sql($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES({f.Schedule},{f.Driver},'SHIFT','MORNING','{date:yyyy-MM-dd}T06:00:00+07','{date:yyyy-MM-dd}T14:00:00+07')");
        f.Clock.Now=f.Day;
    }
    private static async Task<(long Request,long Trip)> MaintenanceHistory(ReturnSourceFixture f,string mode)
    {
        await MaintenanceDriver(f);
        var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var request=await RequestFor(f,trip);
        f.Clock.Now=f.Day.AddHours(2);
        if(mode=="assigned")return(request,trip);
        if(mode=="started"){await f.CommandAsync(trip,"start");return(request,trip);}
        await FulfillmentRun(f,trip,mode=="partial"||mode=="supplement"?7:10,deliveredWeight:mode=="kg"?9:null,collectedWeight:mode=="kg"?9:null);
        await CloseOperationally(f,trip);
        if(mode=="supplement")
        {
            var child=await Supplement(f,trip);await FulfillmentRun(f,child.Trip,2);await CloseOperationally(f,child.Trip);
            var last=await Supplement(f,child.Trip);await FulfillmentRun(f,last.Trip,1);await CloseOperationally(f,last.Trip);
        }
        return(request,trip);
    }
    private static async Task MaintenanceUpgrade(ReturnSourceFixture f,string first="service_fulfillment")
    {
        foreach(var script in new MigrationCatalog().Scripts.SkipWhile(s=>!s.Name.Contains(first)))await f.ApplyAsync(script);
        f.Db.ChangeTracker.Clear();
    }
    private static async Task<FulfillmentMaintenancePlan> MaintenancePlan(ReturnSourceFixture f,int size=100)
    {
        var service=new RequestFulfillmentMaintenanceService(f.Db,f.Clock);var rows=new List<FulfillmentMaintenanceFamily>();long cursor=0;
        do{var page=await service.PreviewAsync(f.Admin,cursor,size);rows.AddRange(page.Families);if(page.NextAfterId is not {} next)break;cursor=next;}while(true);
        return new(1,Guid.NewGuid(),"test_log31_execution",f.Admin,f.Clock.GetUtcNow(),rows);
    }
    private static async Task<(long Id,string Status,long RowVersion)[]> MaintenanceStored(ReturnSourceFixture f)=>
        (await f.Db.TransportRequests.AsNoTracking().OrderBy(r=>r.Id).Select(r=>new{r.Id,r.Status,r.RowVersion}).ToArrayAsync()).Select(r=>(r.Id,r.Status.ToString(),r.RowVersion)).ToArray();

    private static async Task MaintenanceHttpAgreement(ReturnSourceFixture f,HttpClient http,long root,string expected)
    {
        var before=await MaintenanceStored(f);var audits=await f.Db.AuditLogs.CountAsync();
        var progress=(await http.GetFromJsonAsync<RequestFulfillment>($"/api/transport-requests/{root}/fulfillment"))!;
        var requests=(await http.GetFromJsonAsync<TransportRequestPageResponse>("/api/transport-requests?page=1&pageSize=100"))!;
        var request=requests.Items.Single(r=>r.Id==root);
        var requestDetail=(await http.GetFromJsonAsync<TransportRequestDetailResponse>($"/api/transport-requests/{root}"))!;
        var contracts=(await http.GetFromJsonAsync<ContractPage>("/api/contracts?page=1&pageSize=100"))!;
        var contract=contracts.Items.Single(c=>c.RequestId==root);
        var contractDetail=(await http.GetFromJsonAsync<ContractDetail>($"/api/contracts/{contract.Id}"))!;
        var requestStatus=expected switch{"DISPATCHED"=>"Dispatched","IN_PROGRESS"=>"InProgress","COMPLETED"=>"Completed",_=>expected};
        Assert.Equal(requestStatus,request.Status);Assert.Equal(requestStatus,requestDetail.Request.Status);
        foreach(var value in new[]{request.Fulfillment,requestDetail.Request.Fulfillment,contract.Fulfillment,contractDetail.Contract.Fulfillment})
        {Assert.NotNull(value);Assert.Equal(expected,value.RootStatus);Assert.Equal(progress.Basis,value.Basis);Assert.Equal(progress.ExecutionProgressCode,value.ExecutionProgressCode);}
        var ai=System.Text.Json.JsonSerializer.SerializeToElement(
            Logistics.Infrastructure.AiAssistant.AiAssistantService.RequestContext(requestDetail),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)).GetProperty("fulfillment");
        Assert.Equal(progress.Basis,ai.GetProperty("basis").GetString());
        Assert.Equal(progress.ExecutionProgressCode,ai.GetProperty("executionProgressCode").GetString());
        Assert.Equal("ACTIVE",contract.Status);
        Assert.Equal(before,await MaintenanceStored(f));Assert.Equal(audits,await f.Db.AuditLogs.CountAsync());
    }

    [Log31Fact]
    public async Task FulfillmentLiveCommandsKeepAllHttpReadsConsistentWithoutMaintenanceOrGetWrites()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var root=await RequestFor(f,trip);
        await using var app=new TripExecutionApiFactory();using var http=app.CreateClient();
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.Admin));
        await MaintenanceHttpAgreement(f,http,root,"DISPATCHED");
        f.Clock.Now=f.Day.AddHours(2);await f.CommandAsync(trip,"start");await MaintenanceHttpAgreement(f,http,root,"IN_PROGRESS");
        await FulfillmentRun(f,trip,7);await CloseOperationally(f,trip);await MaintenanceHttpAgreement(f,http,root,"IN_PROGRESS");
        var child=await Supplement(f,trip);await FulfillmentRun(f,child.Trip,3);await MaintenanceHttpAgreement(f,http,root,"IN_PROGRESS");
        await CloseOperationally(f,child.Trip);await MaintenanceHttpAgreement(f,http,root,"COMPLETED");
        Assert.True((await f.Planning.ReadTripPlanAsync(trip,default)).IsCurrent);
    }

    [Log31Fact]
    public async Task FulfillmentDepotReturnCommandSyncsLegacyStateInItsTransactionWithoutClosingOutstandingWork()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeFulfillment:true);
        var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var root=await RequestFor(f,trip);f.Clock.Now=f.Day.AddHours(2);
        var work=await DeliverAllAsync(f,trip);await MaintenanceUpgrade(f);
        var tracked=await f.Db.TransportRequests.SingleAsync(r=>r.Id==root);Assert.Equal(TransportRequestStatus.ReadyForDispatch,tracked.Status);
        var started=await f.Service.CommandAsync(f.DriverAccount,trip,"depot-return-start",null,new ExecutionCommand(work.RowVersion,Guid.NewGuid()),default);
        Assert.Equal(TransportRequestStatus.InProgress,(await f.Db.TransportRequests.SingleAsync(r=>r.Id==root)).Status);
        Assert.Equal("IN_PROGRESS",(await Progress(f,root)).RootStatus);
        f.Clock.Now=started.DepotReturn!.EstimatedAt!.Value.AddMinutes(1);
        await f.Service.CommandAsync(f.DriverAccount,trip,"depot-return-confirm",null,new ExecutionCommand(started.RowVersion,Guid.NewGuid()),default);
        Assert.Equal("IN_PROGRESS",(await Progress(f,root)).RootStatus); // Depot return does not replace Admin operational completion.
        await CloseOperationally(f,trip);Assert.Equal("COMPLETED",(await Progress(f,root)).RootStatus);
    }

    [Log31Fact]
    public async Task FulfillmentMaintenanceWaitsForRealRootLockThenRejectsChangedPreview()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeFulfillment:true);var target=await MaintenanceHistory(f,"full");await MaintenanceUpgrade(f);
        var plan=await MaintenancePlan(f);var settings=new NpgsqlConnectionStringBuilder(Connection){ApplicationName="maintenance-lock-"+Guid.NewGuid().ToString("N")};
        await using var connection=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        // The verified fixture endpoint is reused; application_name identifies only this controlled waiter.
        await new NpgsqlCommand($"SET application_name='{settings.ApplicationName}'",connection).ExecuteNonQueryAsync();
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connection).Options);
        await using var held=await f.Connection.BeginTransactionAsync();
        await new NpgsqlCommand($"SELECT 1 FROM transport_requests WHERE request_id={target.Request} FOR UPDATE",f.Connection,held).ExecuteScalarAsync();
        var pending=new RequestFulfillmentMaintenanceService(db,f.Clock).ApplyAsync(plan,f.Admin,"Controlled concurrent update");
        try
        {
            var watch=System.Diagnostics.Stopwatch.StartNew();var waiting=false;
            while(watch.Elapsed<TimeSpan.FromSeconds(3))
            {
                waiting=(bool)(await new NpgsqlCommand($"SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE application_name='{settings.ApplicationName}' AND wait_event_type='Lock')",f.Connection,held).ExecuteScalarAsync())!;
                if(waiting)break;await Task.Delay(20);
            }
            Assert.True(waiting,"Maintenance must actually wait on the other transaction's root lock.");Assert.False(pending.IsCompleted);
            await new NpgsqlCommand($"UPDATE transport_requests SET updated_at=updated_at WHERE request_id={target.Request}",f.Connection,held).ExecuteNonQueryAsync();
        }
        finally{await held.CommitAsync();}
        var report=await pending.WaitAsync(TimeSpan.FromSeconds(10));Assert.Contains(report.Families,r=>r.RequestId==target.Request&&r.Outcome=="Conflict");
        Assert.Equal("READY_FOR_DISPATCH",(await Progress(f,target.Request)).RootStatus);
        Assert.False(await f.Db.AuditLogs.AnyAsync(a=>a.Action=="REQUEST_FULFILLMENT_UPGRADED"));
    }

    [Log31Fact]
    public async Task FulfillmentMaintenancePreviewIsReadOnlyAndUpgradesHistoricalFamiliesWithoutClosingOrDuplicating()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeFulfillment:true);
        var req21=await MaintenanceHistory(f,"full");var req20=await MaintenanceHistory(f,"full");var req18=await MaintenanceHistory(f,"supplement");
        var req16=await MaintenanceHistory(f,"kg");var assigned=await MaintenanceHistory(f,"assigned");
        var running=await MaintenanceHistory(f,"started");var partial=await MaintenanceHistory(f,"partial");
        Assert.All(await MaintenanceStored(f),r=>Assert.Equal("ReadyForDispatch",r.Status));
        await MaintenanceUpgrade(f);
        var before=await MaintenanceStored(f);var audits=await f.Db.AuditLogs.CountAsync();var payments=await f.Db.PaymentTransactions.CountAsync();
        var plan=await MaintenancePlan(f,2);Assert.Equal(plan.Families.Count,plan.Families.Select(r=>r.RequestId).Distinct().Count());
        Assert.Equal(before,await MaintenanceStored(f));Assert.Equal(audits,await f.Db.AuditLogs.CountAsync());
        foreach(var id in new[]{req21.Request,req20.Request,req18.Request})
        {
            var row=plan.Families.Single(r=>r.RequestId==id);Assert.Equal("B",row.Group);Assert.Contains(row.Changes,c=>c.RequestId==id&&c.After=="COMPLETED");
            var evidence=await Progress(f,id);Assert.True(evidence.TransportCompleted);Assert.Equal("Unknown",evidence.ExecutionProgressCode);Assert.False(evidence.CanAssessFinalCollection);
        }
        Assert.Contains(plan.Families.Single(r=>r.RequestId==assigned.Request).Changes,c=>c.After=="DISPATCHED");
        Assert.Contains(plan.Families.Single(r=>r.RequestId==running.Request).Changes,c=>c.After=="IN_PROGRESS");
        Assert.Contains(plan.Families.Single(r=>r.RequestId==partial.Request).Changes,c=>c.After=="IN_PROGRESS");
        var blocked=plan.Families.Single(r=>r.RequestId==req16.Request);Assert.Equal("C",blocked.Group);Assert.Contains("QuantityWeightEvidenceNeedsReview",blocked.Reasons);
        var service=new RequestFulfillmentMaintenanceService(f.Db,f.Clock);var report=await service.ApplyAsync(plan,f.Admin,"Fixture one-time historical upgrade");
        Assert.Equal(6,report.Families.Count(r=>r.Outcome=="Applied"));Assert.Contains(report.Families,r=>r.RequestId==req16.Request&&r.Outcome=="Blocked");
        Assert.Equal("READY_FOR_DISPATCH",(await Progress(f,req16.Request)).RootStatus);
        foreach(var id in new[]{req21.Request,req20.Request,req18.Request})
        {var p=await Progress(f,id);Assert.Equal("COMPLETED",p.RootStatus);Assert.False(p.NeedsStatusReconciliation);Assert.Equal("Completed",p.ExecutionProgressCode);Assert.True(p.CanAssessFinalCollection);}
        Assert.Equal(10,Assert.Single((await Progress(f,req18.Request)).RootLines).DeliveredQuantity);
        Assert.Equal("IN_PROGRESS",(await Progress(f,partial.Request)).RootStatus);Assert.True((await Progress(f,partial.Request)).RootLines.Single().AtWarehouseQuantity>0);
        Assert.True((await f.Planning.ReadTripPlanAsync(req21.Trip,default)).IsCurrent);
        Assert.Equal(payments,await f.Db.PaymentTransactions.CountAsync());Assert.DoesNotContain(await MaintenanceStored(f),r=>r.Status=="Closed");
        var after=await MaintenanceStored(f);var auditAfter=await f.Db.AuditLogs.CountAsync();
        var afterPlan=await MaintenancePlan(f,2);
        foreach(var id in new[]{req21.Request,req20.Request,req18.Request,assigned.Request,running.Request,partial.Request})
            Assert.Equal("A",afterPlan.Families.Single(r=>r.RequestId==id).Group);
        Assert.Equal("C",afterPlan.Families.Single(r=>r.RequestId==req16.Request).Group);
        Assert.DoesNotContain(afterPlan.Families,r=>r.Group=="B");Assert.Contains(plan.Families,r=>r.Group=="A");
        output.WriteLine($"Preview before A/B/C={plan.Families.Count(r=>r.Group=="A")}/{plan.Families.Count(r=>r.Group=="B")}/{plan.Families.Count(r=>r.Group=="C")}; after A/B/C={afterPlan.Families.Count(r=>r.Group=="A")}/{afterPlan.Families.Count(r=>r.Group=="B")}/{afterPlan.Families.Count(r=>r.Group=="C")}; no status/version/audit writes from either preview.");
        var replay=await service.ApplyAsync(plan,f.Admin,"Fixture replay");Assert.Equal(6,replay.Families.Count(r=>r.Outcome=="AlreadyApplied"));
        Assert.Equal(after,await MaintenanceStored(f));Assert.Equal(auditAfter,await f.Db.AuditLogs.CountAsync());
        output.WriteLine($"Synthetic aliases REQ000021={req21.Request}, REQ000020={req20.Request}, REQ000018={req18.Request} -> COMPLETED; REQ000016={req16.Request} stays blocked for quantity/kg; dispatch/started/partial map correctly; root+two supplements processed once; read-only preview, replay/audit/version/payment and plan invariants passed.");
    }

    [Log31Fact]
    public async Task FulfillmentMaintenanceRechecksBasisRollsBackFailedFamilyAndContinuesOtherFamilies()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeFulfillment:true);
        var fail=await MaintenanceHistory(f,"full");var stale=await MaintenanceHistory(f,"full");var valid=await MaintenanceHistory(f,"full");
        await MaintenanceUpgrade(f);var plan=await MaintenancePlan(f);var service=new RequestFulfillmentMaintenanceService(f.Db,f.Clock);
        await Assert.ThrowsAsync<ForbiddenException>(()=>service.PreviewAsync(f.DriverAccount));
        await Assert.ThrowsAsync<ForbiddenException>(()=>service.ApplyAsync(plan,f.DriverAccount,"Unauthorized"));
        await f.Sql($"UPDATE transport_requests SET updated_at=updated_at WHERE request_id={stale.Request}");
        await f.Sql($"CREATE FUNCTION maintenance_failure() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN IF NEW.action=''REQUEST_FULFILLMENT_UPGRADED'' AND NEW.entity_id={fail.Request} THEN RAISE EXCEPTION ''synthetic maintenance failure''; END IF; RETURN NEW; END'; CREATE TRIGGER maintenance_failure BEFORE INSERT ON audit_logs FOR EACH ROW EXECUTE FUNCTION maintenance_failure()");
        try
        {
            var result=await service.ApplyAsync(plan,f.Admin,"Mixed batch fixture");
            Assert.Contains(result.Families,r=>r.RequestId==fail.Request&&r.Outcome=="Failed");Assert.Contains(result.Families,r=>r.RequestId==stale.Request&&r.Outcome=="Conflict");
            Assert.Contains(result.Families,r=>r.RequestId==valid.Request&&r.Outcome=="Applied");
            Assert.Equal("READY_FOR_DISPATCH",(await Progress(f,fail.Request)).RootStatus);Assert.Equal("READY_FOR_DISPATCH",(await Progress(f,stale.Request)).RootStatus);
            Assert.Equal("COMPLETED",(await Progress(f,valid.Request)).RootStatus);
            Assert.False(await f.Db.AuditLogs.AnyAsync(a=>a.EntityId==fail.Request&&(a.Action=="REQUEST_FULFILLMENT_STATUS"||a.Action=="REQUEST_FULFILLMENT_UPGRADED")));
        }
        finally{await f.Sql("DROP TRIGGER maintenance_failure ON audit_logs;DROP FUNCTION maintenance_failure()");}
        var fresh=await MaintenancePlan(f);var repaired=await service.ApplyAsync(fresh,f.Admin,"Retry only after fresh preview");
        Assert.Equal(2,repaired.Families.Count(r=>r.Outcome=="Applied"));Assert.Null(f.Db.Database.CurrentTransaction);
    }

    [Log31Fact]
    public async Task FulfillmentMaintenancePreservesCompletedTripWithMissingOperationalHistory()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeOperations:true);
        var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var root=await RequestFor(f,trip);f.Clock.Now=f.Day.AddHours(2);
        await FulfillmentRun(f,trip,10);
        await f.Sql($"UPDATE trips SET status='COMPLETED',completed_at=work_completed_at WHERE trip_id={trip}");
        await MaintenanceUpgrade(f,"operational_close_and_redelivery");
        var plan=await MaintenancePlan(f);var entry=plan.Families.Single(r=>r.RequestId==root);Assert.Equal("C",entry.Group);Assert.Contains("OperationalHistoryNeedsReview",entry.Reasons);
        var before=await MaintenanceStored(f);var audits=await f.Db.AuditLogs.CountAsync();
        await new RequestFulfillmentMaintenanceService(f.Db,f.Clock).ApplyAsync(plan,f.Admin,"Missing actor fixture");
        Assert.Equal(before,await MaintenanceStored(f));Assert.Equal(audits,await f.Db.AuditLogs.CountAsync());Assert.False((await Progress(f,root)).CanAssessFinalCollection);
    }

    [Log31Fact]
    public async Task FulfillmentMaintenanceCommandPreviewAndApplyUseExplicitAdminAndExpectedDatabase()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeFulfillment:true);var target=await MaintenanceHistory(f,"full");await MaintenanceUpgrade(f);
        var directory=Path.Combine(Path.GetTempPath(),"log33-maintenance-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        var plan=Path.Combine(directory,"preview.json");var report=Path.Combine(directory,"apply.json");
        IConfiguration Config(string mode,string expected="test_log31_execution")=>new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["ConnectionStrings:DefaultConnection"]=Connection,["Migrations:ExpectedDatabase"]=expected,["fulfillment-maintenance"]=mode,
            ["maintenance-admin-id"]=f.Admin.ToString(),["maintenance-plan"]=plan,["maintenance-report"]=report,["maintenance-reason"]="Fixture CLI upgrade"
        }).Build();
        var outputText=new StringWriter();var errors=new StringWriter();var before=await MaintenanceStored(f);
        Assert.Equal(2,await FulfillmentMaintenanceCommands.ExecuteAsync(Config("preview","wrong_database"),outputText,errors));Assert.False(File.Exists(plan));
        Assert.Equal(0,await FulfillmentMaintenanceCommands.ExecuteAsync(Config("preview"),outputText,errors));Assert.Equal(before,await MaintenanceStored(f));
        var preview=JsonSerializer.Deserialize<FulfillmentMaintenancePlan>(await File.ReadAllTextAsync(plan),new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Contains(preview.Families,r=>r.RequestId==target.Request&&r.Group=="B");
        Assert.Equal(0,await FulfillmentMaintenanceCommands.ExecuteAsync(Config("apply"),outputText,errors));Assert.True(File.Exists(report));Assert.Equal("COMPLETED",(await Progress(f,target.Request)).RootStatus);
        Assert.Equal(2,await FulfillmentMaintenanceCommands.ExecuteAsync(Config("apply"),outputText,errors)); // Existing report is never overwritten or re-applied blindly.
    }
}

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public async Task LegacyRetentionRequiresActualEndpointProofAndNeverDeletesUnpublishedReferences()
    {
        await using var c=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        Assert.Equal("test_log31_execution",await new NpgsqlCommand("SELECT current_database()",c).ExecuteScalarAsync());
        async Task Sql(string sql)=>await new NpgsqlCommand(sql,c).ExecuteNonQueryAsync();
        async Task<long> Id(string sql)=>Convert.ToInt64(await new NpgsqlCommand(sql,c).ExecuteScalarAsync());
        await Sql("DROP SCHEMA public CASCADE; CREATE SCHEMA public");
        var scripts=new MigrationCatalog().Scripts;
        foreach(var script in scripts.TakeWhile(s=>!s.Name.Contains("LOG_31")))await Sql(script.Sql);
        var seed=await TripExecutionSeed.CreateAsync(c);
        var vehicle=await Id($"INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3) VALUES ('{seed.Code}-v','Fixture',1000,100) RETURNING vehicle_type_id");
        var driver=await Id($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({seed.DriverAccount},{vehicle},'{seed.Code}-d','Legacy fixture','0901234567','{seed.Code}-l','2031-01-01') RETURNING driver_id");
        var schedule=await Id($"INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('{seed.Code}-s','2030-01-07','2030-01-13','PUBLISHED',CURRENT_TIMESTAMP) RETURNING work_schedule_id");
        await Sql($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES ({schedule},{driver},'SHIFT','MORNING','2030-01-07T06:00:00+07','2030-01-07T14:00:00+07')");
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).Options);
        async Task<(long Trip,long Gps)> Legacy(long request,bool proven)
        {
            var trip=await Id($"INSERT INTO trips(trip_code,request_id,planned_start_at,planned_end_at) VALUES ('{Guid.NewGuid().ToString("N")[..20]}',{request},'2030-01-07T07:00:00+07','2030-01-07T08:00:00+07') RETURNING trip_id");
            await Sql($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {trip},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={request}");
            // Legacy setup uses its SQL schema, before the new EF columns exist.
            await Sql($"UPDATE trips SET execution_start_at='2030-01-07T07:00:00+07',execution_completion_at='2030-01-07T08:00:00+07',occupied_until='2030-01-07T09:00:00+07',planning_basis=repeat('a',64),planning_snapshot='{{}}'::jsonb WHERE trip_id={trip}");
            await Sql($"INSERT INTO trip_assignments(trip_id,driver_id,is_current,assigned_at) VALUES ({trip},{driver},true,CURRENT_TIMESTAMP-interval '4 days')");
            await Sql($"UPDATE trips SET status='IN_PROGRESS',actual_start_at=CURRENT_TIMESTAMP-interval '3 days' WHERE trip_id={trip}");
            await Sql($"UPDATE trip_assignments SET started_at=CURRENT_TIMESTAMP-interval '3 days'+interval '1 minute' WHERE trip_id={trip}");
            foreach(var kind in new[]{"PICKUP","DELIVERY"})
            {
                await Sql($"INSERT INTO stop_cargo_results(trip_stop_id,cargo_lot_id,expected_quantity,actual_quantity,expected_weight_kg,actual_weight_kg,result_status) SELECT s.trip_stop_id,l.cargo_lot_id,100,100,100,100,'FULL' FROM trip_stops s JOIN cargo_lots l ON l.request_id={request} WHERE s.trip_id={trip} AND s.stop_type='{kind}'");
                await Sql($"UPDATE trip_stops SET status='COMPLETED',actual_sequence=planned_sequence,arrived_at=CURRENT_TIMESTAMP-interval '2 days'-interval '2 minutes',completed_at=CURRENT_TIMESTAMP-interval '2 days'-CASE WHEN stop_type='PICKUP' THEN interval '1 minute' ELSE interval '0' END WHERE trip_id={trip} AND stop_type='{kind}'");
            }
            if(!proven)await Sql($"UPDATE trip_stops SET arrived_at=NULL WHERE trip_id={trip} AND stop_type='DELIVERY'");
            await Sql($"UPDATE trips SET status='COMPLETED',completed_at=CURRENT_TIMESTAMP-interval '2 days' WHERE trip_id={trip}");
            var gps=await Id($"INSERT INTO gps_locations(trip_id,driver_id,latitude,longitude,source,recorded_at,received_at) VALUES ({trip},{driver},10,106,'REAL',CURRENT_TIMESTAMP-interval '3 days',CURRENT_TIMESTAMP-interval '3 days') RETURNING gps_location_id");
            await Sql($"UPDATE trip_assignments SET ended_at=(SELECT completed_at FROM trips WHERE trip_id={trip}),is_current=false WHERE trip_id={trip}");
            return (trip,gps);
        }
        var valid=await Legacy(seed.Request,true);
        var second=await TripExecutionSeed.CreateAsync(c);var invalid=await Legacy(second.Request,false);
        foreach(var script in scripts.SkipWhile(s=>!s.Name.Contains("LOG_31")))await Sql(script.Sql);
        Assert.Equal(true,await new NpgsqlCommand($"SELECT public.has_actual_completion_log30({valid.Trip},{driver})",c).ExecuteScalarAsync());
        Assert.Equal(false,await new NpgsqlCommand($"SELECT public.has_actual_completion_log30({invalid.Trip},{driver})",c).ExecuteScalarAsync());
        await Sql($"INSERT INTO gps_realtime_outbox(gps_location_id,created_at,next_attempt_at) VALUES ({valid.Gps},CURRENT_TIMESTAMP,CURRENT_TIMESTAMP)");
        Assert.Equal((0,0),await Logistics.Api.Realtime.GpsRetentionWorker.CleanupAsync(db,DateTimeOffset.UtcNow,default));
        await Sql($"UPDATE gps_realtime_outbox SET published_at=CURRENT_TIMESTAMP WHERE gps_location_id={valid.Gps}");
        var published=await db.GpsRealtimeOutbox.Select(o=>o.PublishedAt!.Value).SingleAsync();
        Assert.Equal((0,0),await Logistics.Api.Realtime.GpsRetentionWorker.CleanupAsync(db,published.AddHours(1).AddMilliseconds(-1),default));
        Assert.Equal((1,1),await Logistics.Api.Realtime.GpsRetentionWorker.CleanupAsync(db,published.AddHours(1),default));
        Assert.True(await db.GpsLocations.AnyAsync(g=>g.Id==invalid.Gps));Assert.False(await db.GpsLocations.AnyAsync(g=>g.Id==valid.Gps));
        Assert.Equal(4,await db.TripStops.CountAsync());Assert.Equal(2,await db.Trips.CountAsync(t=>t.WorkCompletedAt==null));
    }
}
