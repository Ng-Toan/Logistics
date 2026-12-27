using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Logistics.Application.Abstractions.Email;
using Logistics.Application.Contracts;
using Logistics.Application.Geospatial;
using Logistics.Application.Quotations;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.Customers;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.Staff;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Quotations;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Quotations;
using Logistics.IntegrationTests.Support;
using Logistics.Tests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Logistics.IntegrationTests.Staff;

[Collection(PostgreSqlCollection.Name)]
public sealed partial class StaffWorkflowHttpTests
{
    private const string Temporary = "Log29-fixture-temporary!";
    private const string Password = "Log29-fixture-private-password!";
    private const string GatewayKey = "synthetic-vnpay-signature-for-log29";

    [DbUpFact]
    public async Task Staff_login_respects_temporary_password_role_lock_revocation_and_unlock()
    {
        using var data = new DatabaseMigrationTests.OwnedDatabase();
        data.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        using var factory = new Factory(data.ConnectionString);
        await Seed(factory);
        using var admin = factory.CreateClient();
        using var staff = factory.CreateClient();
        using var driver = factory.CreateClient();

        var adminLogin = await Login(admin, "workspace", "log29-admin");
        Assert.Equal("Admin", adminLogin.Role);
        Bearer(admin, adminLogin);
        var driverLogin = await Login(driver, "driver", "log29-driver");
        Assert.Equal("Driver", driverLogin.Role);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(driver, "/api/auth/workspace/login",
            new LoginRequest { Username = "log29-driver", Password = Password })).StatusCode);
        var account = await CreateStaff(admin, "log29-staff-auth");
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(staff, "/api/auth/admin/login",
            new LoginRequest { Username = account.Username, Password = Temporary })).StatusCode);
        var temporary = await Login(staff, "workspace", account.Username, Temporary);
        Assert.Equal("Staff", temporary.Role);
        Assert.True(temporary.MustChangePassword);
        Assert.Null(temporary.RefreshToken);
        Bearer(staff, temporary);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/transport-requests")).StatusCode);
        var active = await ChangeTemporary(staff);
        Bearer(staff, active);
        Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/staff-accounts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/realtime/trips/999/snapshot")).StatusCode);
        await Expect(staff, "/hubs/logistics/negotiate?negotiateVersion=1", new { }, HttpStatusCode.Forbidden);
        var locked = await Send<StaffAccountResponse>(admin, $"/api/staff-accounts/{account.AccountId}/lock",
            new StaffAccountChangeRequest("Kiểm tra thu hồi token"));
        Assert.Equal("LOCKED", locked.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await staff.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(staff, "/api/auth/refresh",
            new RefreshTokenRequest { RefreshToken = active.RefreshToken! })).StatusCode);

        var unlocked = await Send<StaffAccountUnlockResponse>(admin, $"/api/staff-accounts/{account.AccountId}/unlock",
            new StaffAccountChangeRequest("Mở lại để kiểm tra đổi mật khẩu"));
        Assert.Equal(account.AccountId, unlocked.Account.AccountId);
        Assert.True(unlocked.Account.MustChangePassword);
        Assert.Equal(HttpStatusCode.Unauthorized, (await staff.GetAsync("/api/auth/me")).StatusCode);
        Assert.True((await Login(staff, "staff", account.Username, unlocked.TemporaryPassword)).MustChangePassword);
        Assert.Equal(3L, data.Scalar($"SELECT count(*) FROM public.audit_logs WHERE entity_type='ACCOUNT' AND entity_id={account.AccountId} AND actor_account_id={adminLogin.AccountId}"));
    }

    [DbUpFact]
    public Task Staff_drafts_require_review_and_confirmed_deposit_before_trip() => VerifyWorkflow(true);

    [DbUpFact]
    public Task Admin_drafts_require_review_and_confirmed_deposit_before_trip() => VerifyWorkflow(false);

    [DbUpFact]
    public Task Staff_can_read_but_cannot_edit_an_admin_contract_for_their_request() => VerifyWorkflow(true, adminContract: true);

    private static async Task VerifyWorkflow(bool staffDrafts, bool adminContract = false)
    {
        using var data = new DatabaseMigrationTests.OwnedDatabase();
        data.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        using var factory = new Factory(data.ConnectionString);
        var customerId = await Seed(factory);
        using var admin = factory.CreateClient();
        using var staffA = factory.CreateClient();
        using var staffB = factory.CreateClient();
        var adminLogin = await Login(admin, "admin", "log29-admin");
        Bearer(admin, adminLogin);
        var owner = await StartStaff(admin, staffA, "log29-staff-a");
        await StartStaff(admin, staffB, "log29-staff-b");
        var author = staffDrafts ? staffA : admin;

        var lookup = await staffA.GetFromJsonAsync<CustomerLookupItem[]>("/api/customers/lookup?search=Test");
        var matchedCustomer = Assert.Single(lookup!, item => item.Id == customerId);
        Assert.True(matchedCustomer.EligibleForRequest);
        Assert.Equal("0901234567", matchedCustomer.Phone);
        Assert.Equal("log29@example.invalid", matchedCustomer.Email);
        var createdCustomer = await Send<CreateCustomerResponse>(staffA, "/api/customers", new CreateCustomerRequest
        {
            CustomerName = "New synthetic staff customer", CustomerType = "INDIVIDUAL",
            Phone = "0909876543", Email = "log29-created@example.invalid"
        }, HttpStatusCode.Created);
        Assert.False(createdCustomer.VerificationEmailSent);
        await Expect(staffA, $"/api/customers/{createdCustomer.Customer.Id}/verification-email", new { }, HttpStatusCode.Forbidden);

        var request = await CreateRequest(author, customerId, staffDrafts);
        var requestPath = $"/api/transport-requests/{request.Request.Id}";
        var visibleRequests = await staffB.GetFromJsonAsync<TransportRequestPageResponse>("/api/transport-requests?pageSize=1");
        Assert.Equal(0, visibleRequests!.TotalCount);
        Assert.Equal(HttpStatusCode.NotFound, (await staffB.GetAsync(requestPath)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Put(staffB, requestPath, new
        {
            customerId, rowVersion = request.Request.RowVersion,
            stops = request.Stops.Select(stop => new
            {
                stop.Id, stop.ClientKey, stop.SequenceNumber, stop.ContactName, stop.ContactPhone, stop.Address,
                stop.Latitude, stop.Longitude, stop.HandlingProvider, stopType = stop.StopType.ToUpperInvariant()
            }),
            cargoLots = request.CargoLots.Select(lot => new
            {
                lot.Id, lot.ClientKey, lot.CargoName, lot.Quantity, lot.Unit, lot.WeightKg, lot.VolumeM3,
                pickupStopKey = request.Stops.Single(stop => stop.Id == lot.PickupStopId).ClientKey,
                deliveryStopKey = request.Stops.Single(stop => stop.Id == lot.DeliveryStopId).ClientKey
            })
        })).StatusCode);
        request = await Send<TransportRequestDetailResponse>(author, requestPath + "/submit", new { request.Request.RowVersion });
        await Expect(staffA, requestPath + "/approve", new { request.Request.RowVersion }, HttpStatusCode.Forbidden);
        request = await Send<TransportRequestDetailResponse>(admin, requestPath + "/approve", new { request.Request.RowVersion });
        Assert.Equal("Approved", request.Request.Status);
        Assert.Equal(staffDrafts ? owner : adminLogin.AccountId, Assert.IsType<long>(data.Scalar("SELECT created_by_account_id FROM public.transport_requests LIMIT 1")));
        Assert.Equal(HttpStatusCode.NotFound, (await staffB.GetAsync(requestPath)).StatusCode);
        var eligible = await staffA.GetFromJsonAsync<QuotationEligibleRequestPage>("/api/quotations/eligible-requests");
        Assert.Equal(staffDrafts ? 1 : 0, eligible!.TotalCount);

        var vehicle = await PrepareRouteTariff(factory, admin);
        var routePrice = (await author.GetFromJsonAsync<QuotationRoutePreview>(
            $"/api/route-pricing/preview?requestId={request.Request.Id}&vehicleTypeId={vehicle}"))!;
        var quoteInput = new CreateQuotationDraftRequest
        {
            RequestId = request.Request.Id, UseRoutePricing = true, RoutePricingReceipt = routePrice.Receipt
        };
        await Expect(staffB, "/api/quotations", quoteInput, HttpStatusCode.NotFound);
        var quote = await Send<QuotationDetailResponse>(author, "/api/quotations", quoteInput, HttpStatusCode.Created);
        var quotePath = $"/api/quotations/{quote.Quotation.Id}";
        Assert.Equal(HttpStatusCode.NotFound, (await staffB.GetAsync(quotePath)).StatusCode);
        await Expect(admin, quotePath + "/send", new { quote.Quotation.RowVersion }, HttpStatusCode.Conflict);
        await Expect(staffA, quotePath + "/send", new { quote.Quotation.RowVersion }, HttpStatusCode.Forbidden);
        var submitKey = Guid.NewGuid().ToString("N");
        var quoteBeforeSubmit = quote.Quotation.RowVersion;
        var quotePending = await Send<QuotationDetailResponse>(author, quotePath + "/internal-review/submit",
            new { RowVersion = quoteBeforeSubmit }, key: submitKey);
        var replay = await Send<QuotationDetailResponse>(author, quotePath + "/internal-review/submit",
            new { RowVersion = quoteBeforeSubmit }, key: submitKey);
        Assert.Equal(quotePending.Quotation.RowVersion, replay.Quotation.RowVersion);
        Assert.Equal("Draft", quotePending.Quotation.Status);
        Assert.Equal("PENDING_REVIEW", quotePending.Quotation.InternalReview!.Status);
        await Expect(staffA, quotePath + "/internal-review/approve", new { quotePending.Quotation.RowVersion }, HttpStatusCode.Forbidden);
        await Expect(admin, quotePath + "/internal-review/approve", new { RowVersion = quoteBeforeSubmit }, HttpStatusCode.Conflict);
        await Expect(admin, quotePath + "/internal-review/return",
            new { quotePending.Quotation.RowVersion, Reason = " " }, HttpStatusCode.BadRequest);
        quote = await Send<QuotationDetailResponse>(admin, quotePath + "/internal-review/return",
            new { quotePending.Quotation.RowVersion, Reason = "Kiểm tra lại khung giờ" });
        Assert.Equal("Kiểm tra lại khung giờ", quote.Quotation.InternalReview!.ReturnReason);
        await Expect(author, quotePath + "/internal-review/submit", new { quote.Quotation.RowVersion }, HttpStatusCode.Conflict);
        UpdateQuotationDraftRequest QuoteEdit(QuotationDetailResponse draft, bool change = true) => new()
        {
            RequestId = request.Request.Id, RowVersion = draft.Quotation.RowVersion,
            UseRoutePricing = true,
            ValidUntil = change ? draft.Quotation.ValidUntil.AddMinutes(1) : draft.Quotation.ValidUntil,
            Items = draft.Items.Select(line => new QuotationChargeInput
            {
                Id = line.Id, ClientKey = Guid.NewGuid(), SequenceNumber = line.SequenceNumber, ChargeType = line.ChargeType == "TripFare" ? "TRIP_FARE" : line.ChargeType == "ExtraStop" ? "EXTRA_STOP" : line.ChargeType.ToUpperInvariant(),
                Description = line.Description, Quantity = line.Quantity, UnitPrice = decimal.Truncate(line.UnitPrice)
            }).ToList()
        };
        using (var pendingEdit = await Put(author, quotePath, QuoteEdit(quotePending)))
            await AssertStatus(pendingEdit, HttpStatusCode.Conflict);
        var returnedVersion = quote.Quotation.RowVersion;
        using (var unchangedEdit = await Put(author, quotePath, QuoteEdit(quote, change: false)))
            quote = await Result<QuotationDetailResponse>(unchangedEdit, HttpStatusCode.OK);
        Assert.True(quote.Quotation.RowVersion > returnedVersion);
        Assert.Equal("RETURNED", quote.Quotation.InternalReview!.Status);
        Assert.Equal("Kiểm tra lại khung giờ", quote.Quotation.InternalReview.ReturnReason);
        await Expect(author, quotePath + "/internal-review/submit", new { quote.Quotation.RowVersion }, HttpStatusCode.Conflict);
        using (var returnedEdit = await Put(author, quotePath, QuoteEdit(quote)))
            quote = await Result<QuotationDetailResponse>(returnedEdit, HttpStatusCode.OK);
        Assert.Equal("NOT_SUBMITTED", quote.Quotation.InternalReview!.Status);
        Assert.Null(quote.Quotation.InternalReview.SubmittedBy); Assert.Null(quote.Quotation.InternalReview.SubmittedAt);
        Assert.Null(quote.Quotation.InternalReview.DecidedBy); Assert.Null(quote.Quotation.InternalReview.DecidedAt);
        Assert.Null(quote.Quotation.InternalReview.ReturnReason);
        using (var historyScope = factory.Services.CreateScope())
        {
            var db = historyScope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            Assert.True(await db.AuditLogs.AnyAsync(row => row.EntityType == "QUOTATION" && row.EntityId == quote.Quotation.Id
                && row.Action == "QUOTATION_INTERNAL_REVIEW_RETURN" && row.Reason == "Kiểm tra lại khung giờ"));
        }
        quote = await ApproveQuote(author, admin, quote, quotePath);
        using (var approvedEdit = await Put(author, quotePath, QuoteEdit(quote)))
            quote = await Result<QuotationDetailResponse>(approvedEdit, HttpStatusCode.OK);
        Assert.Equal("NOT_SUBMITTED", quote.Quotation.InternalReview!.Status);
        await Expect(admin, quotePath + "/send", new { quote.Quotation.RowVersion }, HttpStatusCode.Conflict);
        quote = await ApproveQuote(author, admin, quote, quotePath);
        await Send<QuotationDispatchResponse>(admin, quotePath + "/send", new { quote.Quotation.RowVersion });
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            var job = await db.QuotationEmailOutbox.SingleAsync(row => row.QuotationId == quote.Quotation.Id);
            var protector = scope.ServiceProvider.GetRequiredService<IQuotationPayloadProtector>();
            var payload = System.Text.Json.JsonSerializer.Deserialize<QuotationEmailPayload>(protector.Unprotect(job.ProtectedPayload))!;
            var reply = await scope.ServiceProvider.GetRequiredService<IQuotationPublicReplyService>()
                .ReplyAsync(payload.Token, new() { Decision = "ACCEPTED" }, default);
            Assert.Equal(QuotationPublicReplyResult.Recorded, reply);
        }

        var terms = new ContractTermsInput
        {
            CustomerAddress = "Synthetic customer address", IssuerName = "Synthetic issuer",
            IssuerAddress = "Synthetic issuer address", IssuerTaxCode = "0000000000",
            IssuerRepresentative = "Test signer", IssuerPhone = "0901234567", LegalTerms = "Synthetic contract terms for testing only", LegalTermsVersion = "fixture-v1"
        };
        var contractInput = new CreateContractInput(quote.Quotation.Id, terms);
        await Expect(staffB, "/api/contracts", contractInput, HttpStatusCode.NotFound);
        var contractAuthor = adminContract ? admin : author;
        var contract = await Send<ContractDetail>(contractAuthor, "/api/contracts", contractInput);
        var draftContracts = await contractAuthor.GetFromJsonAsync<ContractPage>("/api/contracts?status=DRAFT");
        Assert.Contains(draftContracts!.Items, row => row.Id == contract.Contract.Id);
        var activeContracts = await contractAuthor.GetFromJsonAsync<ContractPage>("/api/contracts?status=ACTIVE");
        Assert.DoesNotContain(activeContracts!.Items, row => row.Id == contract.Contract.Id);
        var contractPath = $"/api/contracts/{contract.Contract.Id}";
        Assert.Equal(HttpStatusCode.NotFound, (await staffB.GetAsync(contractPath)).StatusCode);
        if (adminContract)
        {
            Assert.NotNull(await staffA.GetFromJsonAsync<ContractDetail>(contractPath));
            await Expect(staffA, contractPath + "/draft", new UpdateContractInput(contract.Contract.RowVersion, terms), HttpStatusCode.Forbidden);
            await Expect(staffA, contractPath + "/internal-review/submit", new { contract.Contract.RowVersion }, HttpStatusCode.Forbidden);
            return;
        }
        await Expect(admin, contractPath + "/export", new ContractVersionInput(contract.Contract.RowVersion), HttpStatusCode.Conflict);
        contract = await ApproveContract(author, admin, contract, contractPath);
        var previousVersion = contract.Contract.RowVersion;
        contract = await Send<ContractDetail>(author, contractPath + "/draft",
            new UpdateContractInput(previousVersion, terms with { Notes = "Edited after approval" }));
        Assert.Equal("NOT_SUBMITTED", contract.Contract.InternalReview!.Status);
        Assert.True(contract.Contract.RowVersion > previousVersion);
        Assert.Equal("DRAFT", contract.Contract.Status);
        Assert.Null(contract.Contract.CompletedSigningAt);
        Assert.Null(contract.Contract.DepositDueAt);
        await Expect(admin, contractPath + "/export", new ContractVersionInput(contract.Contract.RowVersion), HttpStatusCode.Conflict);
        contract = await ApproveContract(author, admin, contract, contractPath);
        Assert.Equal("APPROVED", contract.Contract.InternalReview!.Status);
        await Expect(staffA, contractPath + "/sign", new { }, HttpStatusCode.Forbidden);
        await Expect(staffA, contractPath + "/deposit/check", new { }, HttpStatusCode.Forbidden);
        var tripInput = new CreateTripRequest(request.Request.Id, DateTimeOffset.UtcNow.AddHours(3), DateTimeOffset.UtcNow.AddHours(4));
        await Expect(staffA, "/api/trips", tripInput, HttpStatusCode.Forbidden);
        await Expect(admin, "/api/trips", tripInput, HttpStatusCode.Conflict);
        contract = await Send<ContractDetail>(admin, contractPath + "/export", new ContractVersionInput(contract.Contract.RowVersion));
        Assert.Equal("PENDING_CONFIRMATION", contract.Contract.Status);
        var pdf = await admin.GetByteArrayAsync(contractPath + "/files/" + Assert.Single(contract.Files).Id);
        contract = await UploadEvidence(admin, contractPath, contract.Contract.RowVersion, pdf);
        contract = await Send<ContractDetail>(admin, contractPath + "/sign",
            new ContractSigningInput(contract.Contract.RowVersion, DateTimeOffset.UtcNow, true));
        Assert.Equal("ACTIVE", contract.Contract.Status);
        await Expect(admin, "/api/trips", tripInput, HttpStatusCode.Conflict);
        await PayDeposit(factory, contract.Contract.Id);
        var trip = await Send<TripDetailResponse>(admin, "/api/trips", tripInput, HttpStatusCode.Created);
        Assert.Equal("WaitingAssignment", trip.Trip.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await staffB.GetAsync($"/api/trips/{trip.Trip.Id}")).StatusCode);
        if (staffDrafts)
        {
            Assert.Equal("PAID", (await staffA.GetFromJsonAsync<ContractDepositState>(contractPath + "/deposit"))!.State);
            var progress = await staffA.GetFromJsonAsync<TripDetailResponse>($"/api/trips/{trip.Trip.Id}");
            Assert.False(progress!.CanEditPlannedTime);
            Assert.Empty(progress.Stops);
            Assert.Equal(2L, data.Scalar($"SELECT count(*) FROM public.audit_logs WHERE entity_id={request.Request.Id} AND entity_type='TRANSPORT_REQUEST' AND actor_type='STAFF' AND actor_account_id={owner}"));
        }
    }

    private static async Task<QuotationDetailResponse> ApproveQuote(HttpClient author, HttpClient admin,
        QuotationDetailResponse quote, string path)
    {
        var pending = await Send<QuotationDetailResponse>(author, path + "/internal-review/submit", new { quote.Quotation.RowVersion });
        return await Send<QuotationDetailResponse>(admin, path + "/internal-review/approve", new { pending.Quotation.RowVersion });
    }

    private static async Task<ContractDetail> ApproveContract(HttpClient author, HttpClient admin, ContractDetail contract, string path)
    {
        var pending = await Send<ContractDetail>(author, path + "/internal-review/submit", new { contract.Contract.RowVersion });
        return await Send<ContractDetail>(admin, path + "/internal-review/approve", new { pending.Contract.RowVersion });
    }

    private static async Task<TransportRequestDetailResponse> CreateRequest(HttpClient author, long customerId, bool excel)
    {
        async Task<RequestStopInput> Stop(string type, int number, Guid? importedKey = null, string? importedAddress = null)
        {
            var key = importedKey ?? Guid.NewGuid();
            var address = importedAddress ?? "Địa chỉ test độc lập";
            var confirmation = await Send<RequestLocationConfirmationResponse>(author, "/api/transport-requests/location-confirmations",
                new ConfirmRequestLocationRequest { ClientKey = key, Address = address, Latitude = 10.77m, Longitude = 106.69m });
            return new RequestStopInput { ClientKey = key, StopType = type, SequenceNumber = number, Address = address,
                ContactName = "Liên hệ test", ContactPhone = "0901234567", Latitude = 10.77m, Longitude = 106.69m,
                LocationConfirmationToken = confirmation.Token, HandlingProvider = "CUSTOMER" };
        }
        if (excel)
        {
            using var workbook = ExcelWorkbooks.Valid();
            workbook.Worksheet("Yêu cầu").Cell(2, 2).Value = "TEST-LOG29";
            using var stream = ExcelWorkbooks.Save(workbook);
            using var form = new MultipartFormDataContent();
            form.Add(new StreamContent(stream), "file", "staff-fixture.xlsx");
            using var importResponse = await author.PostAsync("/api/transport-requests/import/excel", form);
            var imported = await Result<TransportRequestImportResult>(importResponse, HttpStatusCode.OK);
            Assert.False(imported.HasErrors);
            Assert.Equal(customerId, imported.Customer!.Id);
            var stops = new List<RequestStopInput>();
            foreach (var stop in imported.Stops)
                stops.Add(await Stop(stop.StopType!, stop.SequenceNumber!.Value, stop.ClientKey, stop.Address));
            return await Send<TransportRequestDetailResponse>(author, "/api/transport-requests", new CreateTransportRequestDraftRequest
            {
                CustomerId = customerId, SourceType = imported.Source, Stops = stops,
                CargoLots = imported.CargoLots.Select(lot => new CargoLotInput
                {
                    ClientKey = lot.ClientKey, CargoName = lot.CargoName!, Unit = lot.Unit!, Quantity = lot.Quantity,
                    WeightKg = lot.WeightKg, PickupStopKey = lot.PickupStopKey!.Value, DeliveryStopKey = lot.DeliveryStopKey!.Value
                }).ToList()
            }, HttpStatusCode.Created);
        }

        var pickup = await Stop("PICKUP", 1);
        var delivery = await Stop("DELIVERY", 2);
        return await Send<TransportRequestDetailResponse>(author, "/api/transport-requests", new CreateTransportRequestDraftRequest
        {
            CustomerId = customerId, SourceType = "Manual", Stops = [pickup, delivery],
            CargoLots = [new() { CargoName = "Lô test", Unit = "kiện", Quantity = 1, WeightKg = 10, VolumeM3 = 1,
                PickupStopKey = pickup.ClientKey, DeliveryStopKey = delivery.ClientKey }]
        }, HttpStatusCode.Created);
    }

    private static async Task<ContractDetail> UploadEvidence(HttpClient admin, string path, long version, byte[] pdf)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(version.ToString(CultureInfo.InvariantCulture)), "rowVersion");
        using var file = new ByteArrayContent(pdf);
        file.Headers.ContentType = new("application/pdf");
        form.Add(file, "file", "signed-fixture.pdf");
        using var request = new HttpRequestMessage(HttpMethod.Post, path + "/evidence") { Content = form };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var response = await admin.SendAsync(request);
        return await Result<ContractDetail>(response, HttpStatusCode.OK);
    }

    private static async Task PayDeposit(Factory factory, long contractId)
    {
        using var scope = factory.Services.CreateScope();
        var provider = scope.ServiceProvider;
        Assert.True(await provider.GetRequiredService<ContractEmailProcessor>().RunOneAsync(default));
        var link = Assert.IsType<string>(factory.Transport.PaymentLink);
        var token = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(link).Query)["token"].ToString();
        var payments = provider.GetRequiredService<IDepositPaymentService>();
        await payments.BeginAsync(token, "127.0.0.1", default);
        var db = provider.GetRequiredService<LogisticsDbContext>();
        var payment = await db.PaymentTransactions.AsNoTracking().SingleAsync(x => x.ContractId == contractId);
        var fields = new Dictionary<string, string>
        {
            ["vnp_TmnCode"] = "LOG29", ["vnp_TxnRef"] = payment.MerchantReference!,
            ["vnp_Amount"] = ((long)(payment.ExpectedAmount * 100 + 100)).ToString(CultureInfo.InvariantCulture),
            ["vnp_ResponseCode"] = "00", ["vnp_TransactionStatus"] = "00", ["vnp_TransactionNo"] = "12345678",
            ["vnp_PayDate"] = VnPayProtocol.GatewayTime(payment.GatewayCreatedAt!.Value)
        };
        fields["vnp_SecureHash"] = VnPayProtocol.Sign(VnPayProtocol.Canonical(fields), GatewayKey);
        Assert.Equal("04", (await payments.ProcessIpnAsync(fields, default)).RspCode);
        fields["vnp_Amount"] = ((long)(payment.ExpectedAmount * 100)).ToString(CultureInfo.InvariantCulture);
        fields["vnp_SecureHash"] = VnPayProtocol.Sign(VnPayProtocol.Canonical(fields), GatewayKey);
        Assert.Equal("00", (await payments.ProcessIpnAsync(fields, default)).RspCode);
    }

    private static async Task<long> Seed(Factory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var now = DateTimeOffset.UtcNow;
        foreach (var (username, role) in new[] { ("log29-admin", AccountRole.Admin), ("log29-driver", AccountRole.Driver) })
        {
            var account = new Account { Username = username, Role = role, Status = AccountStatus.Active, MustChangePassword = false,
                CreatedAt = now, UpdatedAt = now };
            account.PasswordHash = new PasswordHasher<Account>().HashPassword(account, Password);
            db.Accounts.Add(account);
        }
        var customer = new Customer { CustomerCode = "TEST-LOG29", CustomerName = "Test verified customer", Phone = "0901234567",
            Email = "log29@example.invalid", Type = CustomerType.Individual, IsActive = true, EmailVerifiedAt = now,
            CreatedAt = now, UpdatedAt = now };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();
        return customer.Id;
    }

    private static Task<StaffAccountResponse> CreateStaff(HttpClient admin, string name)
        => Send<StaffAccountResponse>(admin, "/api/staff-accounts", new CreateStaffRequest(name, Temporary), HttpStatusCode.Created);

    private static async Task<long> StartStaff(HttpClient admin, HttpClient staff, string username)
    {
        var account = await CreateStaff(admin, username);
        Bearer(staff, await Login(staff, "staff", username, Temporary));
        Bearer(staff, await ChangeTemporary(staff));
        return account.AccountId;
    }

    private static void Bearer(HttpClient client, LoginResponse response) => client.DefaultRequestHeaders.Authorization = new("Bearer", response.AccessToken);
    private static Task<LoginResponse> Login(HttpClient client, string role, string username, string password = Password)
        => Send<LoginResponse>(client, $"/api/auth/{role}/login", new LoginRequest { Username = username, Password = password });
    private static Task<LoginResponse> ChangeTemporary(HttpClient client)
        => Send<LoginResponse>(client, "/api/auth/change-temporary-password",
            new ChangePasswordRequest { CurrentPassword = Temporary, NewPassword = Password, ConfirmNewPassword = Password });

    private static async Task<HttpResponseMessage> Put(HttpClient client, string path, object input)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = JsonContent.Create(input) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> Post(HttpClient client, string path, object input, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(input) };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString("N"));
        return await client.SendAsync(request);
    }
    private static async Task AssertStatus(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode != expected)
        {
            var details = response.IsSuccessStatusCode ? "" : await response.Content.ReadAsStringAsync();
            Assert.Fail($"{response.RequestMessage?.RequestUri?.AbsolutePath}: expected {expected}, received {response.StatusCode}. {details}");
        }

    }

    private static async Task<T> Result<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        await AssertStatus(response, expected);
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
    private static async Task<T> Send<T>(HttpClient client, string path, object input, HttpStatusCode expected = HttpStatusCode.OK, string? key = null)
    {
        using var response = await Post(client, path, input, key);
        return await Result<T>(response, expected);
    }
    private static async Task Expect(HttpClient client, string path, object input, HttpStatusCode expected)
    {
        using var response = await Post(client, path, input);
        await AssertStatus(response, expected);
    }

    private sealed class FailureLogger : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is not null) Console.Error.WriteLine(exception);
        }
        public void Dispose() { }
    }
    private sealed class Area : IServiceAreaValidator
    {
        public ServiceAreaResult Validate(GeoCoordinate coordinate) => new(coordinate, true, null, "synthetic-test");
    }

    private sealed class MemoryFiles : IContractFileStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _files = new();
        public Task<string> PutAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            var key = new string('a', 32) + Guid.NewGuid().ToString("N");
            _files[key] = bytes.ToArray();
            return Task.FromResult(key);
        }
        public Task<byte[]> ReadAsync(string key, long length, string hash, CancellationToken ct)
            => Task.FromResult(_files[key]);
    }

    private sealed class EmailProtector : IContractEmailProtector
    {
        public string Protect(string value) => "fixture:" + value;
        public string Unprotect(string value) => value["fixture:".Length..];
    }

    private sealed class EmailTransport : IContractEmailTransport
    {
        public string? PaymentLink { get; private set; }
        public Task<ContractTransportResult> SendAsync(ContractEmailPayload payload, string link, CancellationToken ct)
        {
            PaymentLink = link;
            return Task.FromResult(new ContractTransportResult("SENT", null));
        }
    }

    private sealed class Factory(string connection) : WebApplicationFactory<Program>
    {
        public EmailTransport Transport { get; } = new();
        private Dictionary<string, string?> Settings() => new()
        {
            ["ConnectionStrings:DefaultConnection"] = connection,
            ["StaffWorkflow:Enabled"] = "true",
            ["Jwt:Issuer"] = "log29-fixture", ["Jwt:Audience"] = "log29-fixture",
            ["Jwt:SigningKey"] = "very-long-log29-synthetic-signing-key-only",
            ["Jwt:AccessTokenMinutes"] = "15", ["Jwt:PasswordChangeTokenMinutes"] = "10",
            ["Jwt:RefreshTokenDays"] = "7", ["Jwt:MaxFailedLoginAttempts"] = "5", ["Jwt:LockoutMinutes"] = "15",
            ["Smtp:Host"] = "smtp.example.invalid", ["Smtp:Port"] = "587", ["Smtp:FromEmail"] = "smtp@example.invalid",
            ["Smtp:FromName"] = "Synthetic", ["Smtp:Username"] = "synthetic", ["Smtp:Password"] = "placeholder",
            ["CustomerEmailVerification:TokenLifetimeHours"] = "24",
            ["CustomerEmailVerification:VerificationUrl"] = "https://example.invalid/verify",
            ["QuotationDelivery:Enabled"] = "true", ["QuotationDelivery:PublicBaseUrl"] = "https://example.invalid",
            ["QuotationDelivery:KeyRingPath"] = "TEST-ONLY-NOT-OPENED",
            ["ContractEmail:Enabled"] = "true", ["ContractEmail:PaymentPublicOrigin"] = "https://example.invalid",
            ["VnPay:TmnCode"] = "LOG29", ["VnPay:HashSecret"] = GatewayKey,
            ["VnPay:PaymentUrl"] = "https://vnpay.example.invalid/pay", ["VnPay:QueryUrl"] = "https://vnpay.example.invalid/query",
            ["VnPay:ReturnUrl"] = "https://example.invalid/return", ["VnPay:QueryIpAddress"] = "127.0.0.1"
        };
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(c => c.AddInMemoryCollection(Settings()));
            return base.CreateHost(builder);
        }
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureLogging(logging => logging.ClearProviders()
                .AddFilter("Logistics.Api.ExceptionHandling.GlobalExceptionHandler", LogLevel.Error)
                .AddProvider(new FailureLogger()));
            builder.ConfigureAppConfiguration((_, c) => { c.Sources.Clear(); c.AddInMemoryCollection(Settings()); });
            builder.ConfigureTestServices(services =>
            {
                foreach (var worker in services.Where(d => d.ServiceType == typeof(IHostedService)
                    && d.ImplementationType?.Namespace?.StartsWith("Logistics.", StringComparison.Ordinal) == true).ToArray())
                    services.Remove(worker);
                services.RemoveAll<IEmailSender>();
                services.AddSingleton<IEmailSender, QuotationPostgreSqlFixture.FakeSender>();
                services.RemoveAll<IRoutingService>();
                services.AddSingleton<IRoutingService, StaffTestRouting>();
                services.RemoveAll<IServiceAreaValidator>();
                services.AddSingleton<IServiceAreaValidator, Area>();
                services.RemoveAll<IQuotationPayloadProtector>();
                services.AddSingleton<IQuotationPayloadProtector, QuotationPostgreSqlFixture.TestProtector>();
                services.RemoveAll<IContractEmailProtector>();
                services.AddSingleton<IContractEmailProtector, EmailProtector>();
                services.RemoveAll<IContractFileStore>();
                services.AddSingleton<IContractFileStore, MemoryFiles>();
                services.RemoveAll<IContractEmailTransport>();
                services.AddSingleton<IContractEmailTransport>(Transport);
            });
        }
    }
}
