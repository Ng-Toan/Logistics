using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.RegularCustomers;
using Logistics.Contracts.Staff;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.RegularCustomers;

public sealed class RegularCustomerMasterApiTests
{
    private sealed class FixedClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private static HttpClient CreateClient(GeoApiTests.GeoFactory factory, Account account)
    {
        var client = factory.CreateClient();
        var jwt = factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(account, false).Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return client;
    }

    private static async Task<(Account Staff, Customer RegularCustomer, Customer OtherRegularCustomer, VehicleType VehicleType)> SeedAsync(
        GeoApiTests.GeoFactory factory,
        DateTimeOffset now)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();

        var staff = new Account
        {
            Username = "staff_log40",
            PasswordHash = new string('x', 60),
            Role = AccountRole.Staff,
            Status = AccountStatus.Active,
            MustChangePassword = false
        };
        var vehicleType = new VehicleType
        {
            Code = "VAN1T",
            Name = "Xe tải 1 tấn",
            MaximumWeightKg = 1000m,
            MaximumVolumeM3 = 6m,
            IsActive = true
        };
        var customer = new Customer
        {
            CustomerCode = "CUS_REG_1",
            CustomerName = "Khách quen A",
            Type = CustomerType.Business,
            Phone = "0901112222",
            Email = "rega@example.invalid",
            EmailVerifiedAt = now.AddDays(-1),
            IsActive = true,
            IsRegular = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        var other = new Customer
        {
            CustomerCode = "CUS_REG_2",
            CustomerName = "Khách quen B",
            Type = CustomerType.Business,
            Phone = "0903334444",
            Email = "regb@example.invalid",
            EmailVerifiedAt = now.AddDays(-1),
            IsActive = true,
            IsRegular = true,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.Accounts.Add(staff);
        db.VehicleTypes.Add(vehicleType);
        db.Customers.AddRange(customer, other);
        await db.SaveChangesAsync();

        return (staff, customer, other, vehicleType);
    }

    [Fact]
    public async Task Framework_agreement_lifecycle_renewal_and_rbac_work_end_to_end()
    {
        var start = DateTimeOffset.UtcNow.AddMinutes(-5);
        var clock = new FixedClock(start);
        using var factory = new GeoApiTests.GeoFactory(configureExtra: services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(Microsoft.Extensions.Options.Options.Create(
                new Logistics.Application.Staff.StaffWorkflowOptions { Enabled = true }));
        });
        var (staff, customer, _, vehicleType) = await SeedAsync(factory, clock.GetUtcNow());
        using var adminClient = CreateClient(factory, factory.Admin);
        using var staffClient = CreateClient(factory, staff);

        // Staff cannot create a framework agreement.
        var createReq = new CreateFrameworkAgreementRequest
        {
            CustomerId = customer.Id,
            EffectiveFrom = clock.GetUtcNow().AddDays(-10),
            EffectiveTo = clock.GetUtcNow().AddMinutes(2),
            DefaultVehicleTypeId = vehicleType.Id,
            TermsSummary = "Điều khoản quý 2"
        };
        var staffCreate = await staffClient.PostAsJsonAsync("/api/framework-agreements", createReq);
        Assert.Equal(HttpStatusCode.Forbidden, staffCreate.StatusCode);

        // Admin creates DRAFT agreement FWA*.
        var createRes = await adminClient.PostAsJsonAsync("/api/framework-agreements", createReq);
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var fwa1 = (await createRes.Content.ReadFromJsonAsync<FrameworkAgreementResponse>())!;
        Assert.Equal("DRAFT", fwa1.Status);
        Assert.StartsWith("FWA", fwa1.AgreementNumber);

        // Activate fwa1.
        var act1 = await adminClient.PostAsJsonAsync(
            $"/api/framework-agreements/{fwa1.Id}/activate",
            new FrameworkAgreementActionRequest { RowVersion = fwa1.RowVersion });
        Assert.Equal(HttpStatusCode.OK, act1.StatusCode);
        fwa1 = (await act1.Content.ReadFromJsonAsync<FrameworkAgreementResponse>())!;
        Assert.Equal("ACTIVE", fwa1.Status);
        Assert.True(fwa1.IsCurrentlyValid);

        // Staff lookup shows IsRegular and active agreement summary.
        var lookup = await staffClient.GetFromJsonAsync<List<CustomerLookupItem>>("/api/customers/lookup?search=CUS_REG_1");
        Assert.NotNull(lookup);
        var entry = Assert.Single(lookup);
        Assert.True(entry.IsRegular);
        Assert.Equal(fwa1.Id, entry.ActiveFrameworkAgreementId);
        Assert.Equal(fwa1.AgreementNumber, entry.ActiveFrameworkAgreementNumber);

        // Staff can read active agreement endpoint.
        var activeForStaff = await staffClient.GetFromJsonAsync<FrameworkAgreementResponse>(
            $"/api/customers/{customer.Id}/framework-agreements/active");
        Assert.NotNull(activeForStaff);
        Assert.Equal(fwa1.Id, activeForStaff.Id);

        // Updating ACTIVE agreement cannot change EffectiveFrom.
        var badFrom = await adminClient.PutAsJsonAsync($"/api/framework-agreements/{fwa1.Id}", new UpdateFrameworkAgreementRequest
        {
            EffectiveFrom = fwa1.EffectiveFrom.AddDays(-2),
            EffectiveTo = fwa1.EffectiveTo.AddDays(10),
            DefaultVehicleTypeId = vehicleType.Id,
            RowVersion = fwa1.RowVersion
        });
        Assert.Equal(HttpStatusCode.Conflict, badFrom.StatusCode);

        // Creating and trying to activate a second overlapping agreement returns 409 Conflict.
        var fwa2Res = await adminClient.PostAsJsonAsync("/api/framework-agreements", new CreateFrameworkAgreementRequest
        {
            CustomerId = customer.Id,
            EffectiveFrom = clock.GetUtcNow(),
            EffectiveTo = clock.GetUtcNow().AddDays(90),
            DefaultVehicleTypeId = vehicleType.Id
        });
        var fwa2 = (await fwa2Res.Content.ReadFromJsonAsync<FrameworkAgreementResponse>())!;
        var dupActivate = await adminClient.PostAsJsonAsync(
            $"/api/framework-agreements/{fwa2.Id}/activate",
            new FrameworkAgreementActionRequest { RowVersion = fwa2.RowVersion });
        Assert.Equal(HttpStatusCode.Conflict, dupActivate.StatusCode);

        // Advance clock to exact EffectiveTo of fwa1 -> renewal auto-expires fwa1 and activates fwa2.
        clock.Advance(TimeSpan.FromMinutes(2));
        var renewRes = await adminClient.PostAsJsonAsync(
            $"/api/framework-agreements/{fwa2.Id}/activate",
            new FrameworkAgreementActionRequest { RowVersion = fwa2.RowVersion });
        Assert.Equal(HttpStatusCode.OK, renewRes.StatusCode);
        var fwa1After = await adminClient.GetFromJsonAsync<FrameworkAgreementResponse>($"/api/framework-agreements/{fwa1.Id}");
        Assert.Equal("EXPIRED", fwa1After!.Status);

        // Suspend & Resume & MarkExpired checks.
        var fwa2Active = (await renewRes.Content.ReadFromJsonAsync<FrameworkAgreementResponse>())!;
        var suspendRes = await adminClient.PostAsJsonAsync(
            $"/api/framework-agreements/{fwa2Active.Id}/suspend",
            new FrameworkAgreementReasonRequest { Reason = "Tạm rà soát", RowVersion = fwa2Active.RowVersion });
        Assert.Equal(HttpStatusCode.OK, suspendRes.StatusCode);
        var fwa2Suspended = (await suspendRes.Content.ReadFromJsonAsync<FrameworkAgreementResponse>())!;
        Assert.Equal("SUSPENDED", fwa2Suspended.Status);

        var resumeRes = await adminClient.PostAsJsonAsync(
            $"/api/framework-agreements/{fwa2Suspended.Id}/resume",
            new FrameworkAgreementActionRequest { RowVersion = fwa2Suspended.RowVersion });
        Assert.Equal(HttpStatusCode.OK, resumeRes.StatusCode);

        var fwa2Resumed = (await resumeRes.Content.ReadFromJsonAsync<FrameworkAgreementResponse>())!;
        var earlyExpire = await adminClient.PostAsJsonAsync(
            $"/api/framework-agreements/{fwa2Resumed.Id}/expire",
            new FrameworkAgreementActionRequest { RowVersion = fwa2Resumed.RowVersion });
        Assert.Equal(HttpStatusCode.Conflict, earlyExpire.StatusCode);

        // Terminate succeeds and is terminal.
        var termRes = await adminClient.PostAsJsonAsync(
            $"/api/framework-agreements/{fwa2Resumed.Id}/terminate",
            new FrameworkAgreementReasonRequest { Reason = "Dừng hợp tác", RowVersion = fwa2Resumed.RowVersion });
        Assert.Equal(HttpStatusCode.OK, termRes.StatusCode);
        Assert.Equal("TERMINATED", (await termRes.Content.ReadFromJsonAsync<FrameworkAgreementResponse>())!.Status);
    }

    [Fact]
    public async Task Saved_addresses_and_templates_enforce_hmac_ownership_rbac_and_sequence_swap()
    {
        var clock = new FixedClock(DateTimeOffset.UtcNow.AddMinutes(-2));
        using var factory = new GeoApiTests.GeoFactory(configureExtra: services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(Microsoft.Extensions.Options.Options.Create(
                new Logistics.Application.Staff.StaffWorkflowOptions { Enabled = true }));
        });
        var (staff, customer, other, vehicleType) = await SeedAsync(factory, clock.GetUtcNow());
        using var adminClient = CreateClient(factory, factory.Admin);
        using var staffClient = CreateClient(factory, staff);

        var locService = factory.Services.GetRequiredService<IRequestLocationConfirmationService>();
        var pKey = Guid.NewGuid();
        var dKey = Guid.NewGuid();
        var pTok = locService.Confirm(new ConfirmRequestLocationRequest
        {
            ClientKey = pKey,
            Address = "123 Lê Lợi, Quận 1",
            Latitude = 10.772530m,
            Longitude = 106.698037m
        }).Token;
        var dTok = locService.Confirm(new ConfirmRequestLocationRequest
        {
            ClientKey = dKey,
            Address = "456 Nguyễn Huệ, Quận 1",
            Latitude = 10.773500m,
            Longitude = 106.703000m
        }).Token;

        // Tampered token rejected.
        var badAddr = await adminClient.PostAsJsonAsync($"/api/customers/{customer.Id}/saved-addresses", new UpsertSavedAddressRequest
        {
            ClientKey = pKey,
            Label = "Kho Q1",
            Address = "123 Lê Lợi, Quận 1",
            Latitude = 10.772530m,
            Longitude = 106.698037m,
            LocationConfirmationToken = pTok + "tamper",
            DefaultContactName = "Nguyễn Văn A",
            DefaultContactPhone = "0901234567",
            DefaultHandlingProvider = "COMPANY"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badAddr.StatusCode);

        // Staff cannot create saved address.
        var staffAddr = await staffClient.PostAsJsonAsync($"/api/customers/{customer.Id}/saved-addresses", new UpsertSavedAddressRequest
        {
            ClientKey = pKey,
            Label = "Kho Q1",
            Address = "123 Lê Lợi, Quận 1",
            Latitude = 10.772530m,
            Longitude = 106.698037m,
            LocationConfirmationToken = pTok,
            DefaultContactName = "Nguyễn Văn A",
            DefaultContactPhone = "0901234567",
            DefaultHandlingProvider = "COMPANY"
        });
        Assert.Equal(HttpStatusCode.Forbidden, staffAddr.StatusCode);

        // Admin creates two saved addresses.
        var pickupAddrRes = await adminClient.PostAsJsonAsync($"/api/customers/{customer.Id}/saved-addresses", new UpsertSavedAddressRequest
        {
            ClientKey = pKey,
            Label = "Kho lấy Q1",
            Address = "123 Lê Lợi, Quận 1",
            Latitude = 10.772530m,
            Longitude = 106.698037m,
            LocationConfirmationToken = pTok,
            DefaultContactName = "Nguyễn Văn A",
            DefaultContactPhone = "0901234567",
            DefaultHandlingProvider = "COMPANY"
        });
        Assert.Equal(HttpStatusCode.Created, pickupAddrRes.StatusCode);
        var pickupAddr = (await pickupAddrRes.Content.ReadFromJsonAsync<SavedAddressResponse>())!;

        var deliveryAddrRes = await adminClient.PostAsJsonAsync($"/api/customers/{customer.Id}/saved-addresses", new UpsertSavedAddressRequest
        {
            ClientKey = dKey,
            Label = "Điểm giao Q1",
            Address = "456 Nguyễn Huệ, Quận 1",
            Latitude = 10.773500m,
            Longitude = 106.703000m,
            LocationConfirmationToken = dTok,
            DefaultContactName = "Trần Thị B",
            DefaultContactPhone = "0902345678",
            DefaultHandlingProvider = "CUSTOMER"
        });
        Assert.Equal(HttpStatusCode.Created, deliveryAddrRes.StatusCode);
        var deliveryAddr = (await deliveryAddrRes.Content.ReadFromJsonAsync<SavedAddressResponse>())!;

        // Staff can mint a fresh HMAC token from an owned active saved address.
        var draftClientKey = Guid.NewGuid();
        var mintRes = await staffClient.PostAsJsonAsync(
            $"/api/customers/{customer.Id}/saved-addresses/{pickupAddr.Id}/location-confirmation",
            new SavedAddressLocationConfirmationRequest { ClientKey = draftClientKey });
        Assert.Equal(HttpStatusCode.OK, mintRes.StatusCode);
        var minted = (await mintRes.Content.ReadFromJsonAsync<RequestLocationConfirmationResponse>())!;
        locService.Validate(new RequestStopInput
        {
            ClientKey = draftClientKey,
            StopType = "PICKUP",
            SequenceNumber = 1,
            ContactName = pickupAddr.ContactName,
            ContactPhone = pickupAddr.ContactPhone,
            Address = pickupAddr.Address,
            Latitude = pickupAddr.Latitude,
            Longitude = pickupAddr.Longitude,
            LocationConfirmationToken = minted.Token
        });

        // Wrong customer cannot mint confirmation for pickupAddr.
        var wrongMint = await staffClient.PostAsJsonAsync(
            $"/api/customers/{other.Id}/saved-addresses/{pickupAddr.Id}/location-confirmation",
            new SavedAddressLocationConfirmationRequest { ClientKey = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.NotFound, wrongMint.StatusCode);

        // Wrong customer saved address rejected on template creation.
        var wrongTpl = await adminClient.PostAsJsonAsync($"/api/customers/{other.Id}/order-templates", new UpsertOrderTemplateRequest
        {
            TemplateName = "Mẫu sai chủ",
            DefaultVehicleTypeId = vehicleType.Id,
            Stops =
            [
                new OrderTemplateStopInput { ClientKey = pKey, SavedAddressId = pickupAddr.Id, SequenceNumber = 1, StopType = "PICKUP" },
                new OrderTemplateStopInput { ClientKey = dKey, SavedAddressId = deliveryAddr.Id, SequenceNumber = 2, StopType = "DELIVERY" }
            ],
            Lots =
            [
                new OrderTemplateLotInput { PickupStopKey = pKey, DeliveryStopKey = dKey, CargoName = "Hàng mẫu", Unit = "BOX", Quantity = 1m, WeightKg = 10m }
            ]
        });
        Assert.Equal(HttpStatusCode.BadRequest, wrongTpl.StatusCode);

        // Valid template creation by Admin.
        var tplRes = await adminClient.PostAsJsonAsync($"/api/customers/{customer.Id}/order-templates", new UpsertOrderTemplateRequest
        {
            TemplateName = "Mẫu tuyến Q1",
            DefaultVehicleTypeId = vehicleType.Id,
            Stops =
            [
                new OrderTemplateStopInput { ClientKey = pKey, SavedAddressId = pickupAddr.Id, SequenceNumber = 1, StopType = "PICKUP" },
                new OrderTemplateStopInput { ClientKey = dKey, SavedAddressId = deliveryAddr.Id, SequenceNumber = 2, StopType = "DELIVERY" }
            ],
            Lots =
            [
                new OrderTemplateLotInput { PickupStopKey = pKey, DeliveryStopKey = dKey, CargoName = "Hàng điện tử", Unit = "BOX", Quantity = 5m, WeightKg = 50m }
            ]
        });
        Assert.Equal(HttpStatusCode.Created, tplRes.StatusCode);
        var tpl = (await tplRes.Content.ReadFromJsonAsync<OrderTemplateDetailResponse>())!;
        Assert.StartsWith("TPL", tpl.Summary.TemplateCode);

        // Delivery before pickup is rejected by OrderTemplateValidator.
        var invalidOrderRes = await adminClient.PutAsJsonAsync($"/api/customers/{customer.Id}/order-templates/{tpl.Summary.Id}", new UpsertOrderTemplateRequest
        {
            TemplateName = "Mẫu sai thứ tự",
            DefaultVehicleTypeId = vehicleType.Id,
            RowVersion = tpl.Summary.RowVersion,
            Stops =
            [
                new OrderTemplateStopInput { ClientKey = pKey, SavedAddressId = pickupAddr.Id, SequenceNumber = 2, StopType = "PICKUP" },
                new OrderTemplateStopInput { ClientKey = dKey, SavedAddressId = deliveryAddr.Id, SequenceNumber = 1, StopType = "DELIVERY" }
            ],
            Lots =
            [
                new OrderTemplateLotInput { PickupStopKey = pKey, DeliveryStopKey = dKey, CargoName = "Hàng điện tử", Unit = "BOX", Quantity = 5m, WeightKg = 50m }
            ]
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalidOrderRes.StatusCode);

        // Add a second pickup stop and a manual map-picked delivery stop (seq 3).
        var manualKey = Guid.NewGuid();
        var manualAddress = "789 Điện Biên Phủ, Bình Thạnh";
        var manualLat = 10.801234m;
        var manualLng = 106.712345m;
        var manualTok = locService.Confirm(new ConfirmRequestLocationRequest
        {
            ClientKey = manualKey,
            Address = manualAddress,
            Latitude = manualLat,
            Longitude = manualLng
        }).Token;

        var multiStopRes = await adminClient.PutAsJsonAsync($"/api/customers/{customer.Id}/order-templates/{tpl.Summary.Id}", new UpsertOrderTemplateRequest
        {
            TemplateName = "Mẫu hai điểm lấy",
            DefaultVehicleTypeId = vehicleType.Id,
            RowVersion = tpl.Summary.RowVersion,
            Stops =
            [
                new OrderTemplateStopInput { ClientKey = pKey, SavedAddressId = pickupAddr.Id, SequenceNumber = 1, StopType = "PICKUP" },
                new OrderTemplateStopInput { ClientKey = dKey, SavedAddressId = deliveryAddr.Id, SequenceNumber = 2, StopType = "PICKUP" },
                new OrderTemplateStopInput
                {
                    ClientKey = manualKey,
                    SequenceNumber = 3,
                    StopType = "DELIVERY",
                    Address = manualAddress,
                    Latitude = manualLat,
                    Longitude = manualLng,
                    LocationConfirmationToken = manualTok,
                    ContactName = "Lê Văn C",
                    ContactPhone = "0903456789",
                    HandlingProvider = "COMPANY"
                }
            ],
            Lots =
            [
                new OrderTemplateLotInput { PickupStopKey = pKey, DeliveryStopKey = manualKey, CargoName = "Hàng điện tử", Unit = "BOX", Quantity = 5m, WeightKg = 50m }
            ]
        });
        Assert.Equal(HttpStatusCode.OK, multiStopRes.StatusCode);
        var multiTpl = (await multiStopRes.Content.ReadFromJsonAsync<OrderTemplateDetailResponse>())!;
        var manualStop = Assert.Single(multiTpl.Stops, s => s.SavedAddressId is null);

        // Valid swap between two pickup stops without collision, while editing template name
        // and keeping the unchanged manual map-picked stop without sending a new token.
        var updateRes = await adminClient.PutAsJsonAsync($"/api/customers/{customer.Id}/order-templates/{multiTpl.Summary.Id}", new UpsertOrderTemplateRequest
        {
            TemplateName = "Mẫu tuyến Q1 (đổi thứ tự)",
            DefaultVehicleTypeId = vehicleType.Id,
            RowVersion = multiTpl.Summary.RowVersion,
            Stops =
            [
                new OrderTemplateStopInput { ClientKey = pKey, SavedAddressId = pickupAddr.Id, SequenceNumber = 2, StopType = "PICKUP" },
                new OrderTemplateStopInput { ClientKey = dKey, SavedAddressId = deliveryAddr.Id, SequenceNumber = 1, StopType = "PICKUP" },
                new OrderTemplateStopInput
                {
                    ClientKey = manualKey,
                    Id = manualStop.Id,
                    SequenceNumber = 3,
                    StopType = "DELIVERY",
                    Address = manualAddress,
                    Latitude = manualLat,
                    Longitude = manualLng,
                    LocationConfirmationToken = null,
                    ContactName = "Lê Văn C",
                    ContactPhone = "0903456789",
                    HandlingProvider = "COMPANY"
                }
            ],
            Lots =
            [
                new OrderTemplateLotInput { PickupStopKey = pKey, DeliveryStopKey = manualKey, CargoName = "Hàng điện tử", Unit = "BOX", Quantity = 5m, WeightKg = 50m }
            ]
        });
        Assert.Equal(HttpStatusCode.OK, updateRes.StatusCode);
        var updatedTpl = (await updateRes.Content.ReadFromJsonAsync<OrderTemplateDetailResponse>())!;
        Assert.Equal(1, updatedTpl.Stops[0].SequenceNumber);
        Assert.Equal(deliveryAddr.Id, updatedTpl.Stops[0].SavedAddressId);
        Assert.Equal(2, updatedTpl.Stops[1].SequenceNumber);
        Assert.Equal(pickupAddr.Id, updatedTpl.Stops[1].SavedAddressId);
        Assert.Equal(3, updatedTpl.Stops[2].SequenceNumber);
        Assert.Equal("DELIVERY", updatedTpl.Stops[2].StopType);

        var manualStopAfterSwap = updatedTpl.Stops[2];
        var savedStopAfterSwap = updatedTpl.Stops[1];

        // Changing manual stop address without a fresh token must fail.
        var changedAddrRes = await adminClient.PutAsJsonAsync($"/api/customers/{customer.Id}/order-templates/{updatedTpl.Summary.Id}", new UpsertOrderTemplateRequest
        {
            TemplateName = "Mẫu đổi địa chỉ thiếu token",
            DefaultVehicleTypeId = vehicleType.Id,
            RowVersion = updatedTpl.Summary.RowVersion,
            Stops =
            [
                new OrderTemplateStopInput { ClientKey = dKey, SavedAddressId = deliveryAddr.Id, SequenceNumber = 1, StopType = "PICKUP" },
                new OrderTemplateStopInput { ClientKey = pKey, SavedAddressId = pickupAddr.Id, SequenceNumber = 2, StopType = "PICKUP" },
                new OrderTemplateStopInput
                {
                    ClientKey = manualKey,
                    Id = manualStopAfterSwap.Id,
                    SequenceNumber = 3,
                    StopType = "DELIVERY",
                    Address = "790 Điện Biên Phủ, Bình Thạnh",
                    Latitude = manualLat,
                    Longitude = manualLng,
                    LocationConfirmationToken = null,
                    ContactName = "Lê Văn C",
                    ContactPhone = "0903456789",
                    HandlingProvider = "COMPANY"
                }
            ],
            Lots =
            [
                new OrderTemplateLotInput { PickupStopKey = pKey, DeliveryStopKey = manualKey, CargoName = "Hàng điện tử", Unit = "BOX", Quantity = 5m, WeightKg = 50m }
            ]
        });
        Assert.Equal(HttpStatusCode.BadRequest, changedAddrRes.StatusCode);

        // Clearing SavedAddressId on an existing saved-address stop without a fresh token must fail.
        var detachSavedRes = await adminClient.PutAsJsonAsync($"/api/customers/{customer.Id}/order-templates/{updatedTpl.Summary.Id}", new UpsertOrderTemplateRequest
        {
            TemplateName = "Mẫu bỏ sổ địa chỉ thiếu token",
            DefaultVehicleTypeId = vehicleType.Id,
            RowVersion = updatedTpl.Summary.RowVersion,
            Stops =
            [
                new OrderTemplateStopInput { ClientKey = dKey, SavedAddressId = deliveryAddr.Id, SequenceNumber = 1, StopType = "PICKUP" },
                new OrderTemplateStopInput
                {
                    ClientKey = pKey,
                    Id = savedStopAfterSwap.Id,
                    SavedAddressId = null,
                    SequenceNumber = 2,
                    StopType = "PICKUP",
                    Address = savedStopAfterSwap.Address,
                    Latitude = savedStopAfterSwap.Latitude,
                    Longitude = savedStopAfterSwap.Longitude,
                    LocationConfirmationToken = null,
                    ContactName = savedStopAfterSwap.ContactName,
                    ContactPhone = savedStopAfterSwap.ContactPhone,
                    HandlingProvider = savedStopAfterSwap.HandlingProvider
                },
                new OrderTemplateStopInput
                {
                    ClientKey = manualKey,
                    Id = manualStopAfterSwap.Id,
                    SequenceNumber = 3,
                    StopType = "DELIVERY",
                    Address = manualAddress,
                    Latitude = manualLat,
                    Longitude = manualLng,
                    LocationConfirmationToken = null,
                    ContactName = "Lê Văn C",
                    ContactPhone = "0903456789",
                    HandlingProvider = "COMPANY"
                }
            ],
            Lots =
            [
                new OrderTemplateLotInput { PickupStopKey = pKey, DeliveryStopKey = manualKey, CargoName = "Hàng điện tử", Unit = "BOX", Quantity = 5m, WeightKg = 50m }
            ]
        });
        Assert.Equal(HttpStatusCode.BadRequest, detachSavedRes.StatusCode);

        // Deactivate template -> Staff gets 404 on GetById, Admin still gets 200.
        var deactTpl = await adminClient.DeleteAsync(
            $"/api/customers/{customer.Id}/order-templates/{updatedTpl.Summary.Id}?rowVersion={updatedTpl.Summary.RowVersion}");
        Assert.Equal(HttpStatusCode.NoContent, deactTpl.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await staffClient.GetAsync($"/api/customers/{customer.Id}/order-templates/{updatedTpl.Summary.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await adminClient.GetAsync($"/api/customers/{customer.Id}/order-templates/{updatedTpl.Summary.Id}")).StatusCode);

        // Deactivate saved address -> cannot mint token or use in template.
        var deactAddr = await adminClient.DeleteAsync(
            $"/api/customers/{customer.Id}/saved-addresses/{pickupAddr.Id}?rowVersion={pickupAddr.RowVersion}");
        Assert.Equal(HttpStatusCode.NoContent, deactAddr.StatusCode);
        var mintAfterDeact = await staffClient.PostAsJsonAsync(
            $"/api/customers/{customer.Id}/saved-addresses/{pickupAddr.Id}/location-confirmation",
            new SavedAddressLocationConfirmationRequest { ClientKey = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.NotFound, mintAfterDeact.StatusCode);
    }
}
