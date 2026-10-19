using Logistics.Application.Abstractions.Email;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Authentication;
using Logistics.Infrastructure.Customers;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.TransportRequests;

public sealed class Log21PostgreSqlFactAttribute : FactAttribute
{
    public Log21PostgreSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LOGISTICS_LOG21_TEST_DATABASE")))
            Skip = "Requires separately prepared test_log21_* database; never use project/team DB.";
    }
}

// Real production services/SQL constraints. Opt-in is separate from existing team test variables.
// Fixtures are uniquely named and retained in the dedicated DB; no broad cleanup or schema changes.
[Collection(Logistics.IntegrationTests.Support.PostgreSqlCollection.Name)]
public sealed partial class TransportRequestPostgreSqlTests
{
    private sealed class Area : IServiceAreaValidator
    { public ServiceAreaResult Validate(GeoCoordinate point) => new(point, true, null, "synthetic-test"); }
    private sealed class NoMail : IEmailSender
    { public Task SendAsync(string to, string subject, string body, CancellationToken token = default) => throw new InvalidOperationException("Email must not be used by these tests."); }

    private static LogisticsDbContext Db()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("LOGISTICS_LOG21_TEST_DATABASE"));
        if (settings.Database is null || !settings.Database.StartsWith("test_log21_", StringComparison.Ordinal))
            throw new InvalidOperationException("Only dedicated test_log21_* database is allowed.");
        var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(settings.ConnectionString).Options);
        try
        {
            db.Database.OpenConnection();
            using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT current_database()";
            if (!string.Equals(command.ExecuteScalar() as string, settings.Database, StringComparison.Ordinal))
                throw new InvalidOperationException("Actual database differs from explicitly configured test database.");
            command.CommandText = "SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='public' AND table_name='request_stops' AND column_name='location_confirmed_at')";
            if (command.ExecuteScalar() is not true)
                throw new InvalidOperationException("Dedicated test schema must be prepared manually with the LOG21 migration before write tests.");
            return db;
        }
        catch { db.Dispose(); throw; }
    }
    private static RequestLocationConfirmationService Receipts() => new(
        Options.Create(new JwtOptions { SigningKey = "LOG21-tests-only-key-at-least-32-characters" }), new Area(), TimeProvider.System);
    private static TransportRequestWriteService Service(LogisticsDbContext db, ITransportRequestReadService? read = null) => new(
        db, new CustomerService(db, new(), Options.Create(new CustomerEmailVerificationOptions
        { VerificationUrl = "https://example.invalid/customer/verify-email", TokenLifetimeHours = 24 }), TimeProvider.System, new NoMail()),
        read ?? new TransportRequestReadService(db), new Area(), TimeProvider.System, Receipts());

    private static async Task<long> Customer(bool verified = true)
    {
        await using var db = Db();
        var suffix = Guid.NewGuid().ToString("N");
        var customer = new Customer { CustomerCode = "L21" + suffix[..20], CustomerName = "LOG21 isolated fixture",
            Type = CustomerType.Individual, Phone = "0901234567", Email = suffix + "@example.invalid",
            IsActive = true, EmailVerifiedAt = verified ? DateTimeOffset.UtcNow : null,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        db.Customers.Add(customer); await db.SaveChangesAsync(); return customer.Id;
    }

    private static CreateTransportRequestDraftRequest Input(long customer, bool confirm = true)
    {
        RequestStopInput Stop(string type, int sequence)
        {
            var key = Guid.NewGuid();
            var token = confirm ? Receipts().Confirm(new() { ClientKey = key, Address = "Địa chỉ fixture",
                Latitude = 10.77m, Longitude = 106.69m }).Token : null;
            return new() { ClientKey = key, StopType = type, SequenceNumber = sequence,
                ContactName = "Liên hệ", ContactPhone = "0901234567", Address = "Địa chỉ fixture",
                Latitude = 10.77m, Longitude = 106.69m, LocationConfirmationToken = token };
        }
        var pickup = Stop("PICKUP", 1); var delivery = Stop("DELIVERY", 2);
        return new() { CustomerId = customer, Stops = [pickup, delivery], CargoLots = [new()
        { CargoName = "Lô fixture", Unit = "kiện", Quantity = 10m, WeightKg = 100m, VolumeM3 = 1m,
            PickupStopKey = pickup.ClientKey, DeliveryStopKey = delivery.ClientKey }] };
    }
    private static UpdateTransportRequestDraftRequest Update(TransportRequestDetailResponse detail, decimal weight = 120m)
    {
        var keys = detail.Stops.ToDictionary(s => s.Id, _ => Guid.NewGuid());
        return new() { CustomerId = detail.Request.CustomerId, RowVersion = detail.Request.RowVersion,
            Stops = detail.Stops.Select(s => new RequestStopInput { Id = s.Id, ClientKey = keys[s.Id],
                StopType = s.StopType == "Pickup" ? "PICKUP" : "DELIVERY", SequenceNumber = s.SequenceNumber,
                ContactName = s.ContactName, ContactPhone = s.ContactPhone, Address = s.Address,
                Latitude = s.Latitude, Longitude = s.Longitude }).ToList(),
            CargoLots = detail.CargoLots.Select(l => new CargoLotInput { Id = l.Id, CargoName = l.CargoName,
                Unit = l.Unit, Quantity = l.Quantity, WeightKg = weight, VolumeM3 = l.VolumeM3,
                PickupStopKey = keys[l.PickupStopId], DeliveryStopKey = keys[l.DeliveryStopId] }).ToList() };
    }

    private static RequestStopInput CopyStop(RequestStopInput s, int sequence, string? address = null) => new()
    {
        Id = s.Id, ClientKey = s.ClientKey, StopType = s.StopType, SequenceNumber = sequence,
        ContactName = s.ContactName, ContactPhone = s.ContactPhone, Address = address ?? s.Address,
        Latitude = s.Latitude, Longitude = s.Longitude, WindowStartAt = s.WindowStartAt, WindowEndAt = s.WindowEndAt,
        LocationConfirmationToken = address is null ? s.LocationConfirmationToken : null
    };

    [Log21PostgreSqlFact]
    public async Task ReorderingPickups_PreservesIdsAndCargoLinks()
    {
        var customer = await Customer(); var input = Input(customer);
        var extraKey = Guid.NewGuid();
        var extra = new RequestStopInput { ClientKey = extraKey, StopType = "PICKUP", SequenceNumber = 2,
            ContactName = "Extra pickup", ContactPhone = "0901234567", Address = "Địa chỉ fixture",
            Latitude = 10.77m, Longitude = 106.69m, LocationConfirmationToken = Receipts().Confirm(new()
                { ClientKey = extraKey, Address = "Địa chỉ fixture", Latitude = 10.77m, Longitude = 106.69m }).Token };
        await using var db = Db();
        var created = await Service(db).CreateDraftAsync(new() { CustomerId = customer,
            Stops = [input.Stops[0], extra, CopyStop(input.Stops[1], 3)], CargoLots = input.CargoLots });
        var update = Update(created);
        var changed = new UpdateTransportRequestDraftRequest { CustomerId = customer, RowVersion = created.Request.RowVersion,
            Stops = update.Stops.Select(s => CopyStop(s, s.StopType == "PICKUP" ? 3 - s.SequenceNumber : s.SequenceNumber)).ToList(),
            CargoLots = update.CargoLots };
        var result = await Service(db).UpdateDraftAsync(created.Request.Id, changed);
        Assert.Equal(created.CargoLots.Single().PickupStopId, result.CargoLots.Single().PickupStopId);
        Assert.Equal(created.Stops[0].Id, result.Stops.Single(s => s.SequenceNumber == 2).Id);
    }

    [Log21PostgreSqlFact]
    public async Task AddressChange_ClearsConfirmationAfterReopen()
    {
        var customer = await Customer(); await using var db = Db();
        var created = await Service(db).CreateDraftAsync(Input(customer));
        var update = Update(created);
        var changed = new UpdateTransportRequestDraftRequest { CustomerId = customer, RowVersion = created.Request.RowVersion,
            Stops = update.Stops.Select((s, i) => CopyStop(s, s.SequenceNumber, i == 0 ? "Địa chỉ vừa sửa" : null)).ToList(),
            CargoLots = update.CargoLots };
        await Service(db).UpdateDraftAsync(created.Request.Id, changed);
        await using var check = Db();
        var reopened = await new TransportRequestReadService(check).GetByIdAsync(created.Request.Id);
        Assert.Null(reopened.Stops.Single(s => s.Id == created.Stops[0].Id).LocationConfirmedAt);
        Assert.NotNull(reopened.Stops.Single(s => s.Id == created.Stops[1].Id).LocationConfirmedAt);
    }

    [Log21PostgreSqlFact]
    public async Task SaveReopenUpdateSubmit_PersistsGraphAndBlocksFurtherEditing()
    {
        var customer = await Customer(); TransportRequestDetailResponse created;
        await using (var db = Db()) created = await Service(db).CreateDraftAsync(Input(customer));
        await using var fresh = Db(); var read = new TransportRequestReadService(fresh);
        var reopened = await read.GetByIdAsync(created.Request.Id);
        Assert.All(reopened.Stops, s => Assert.NotNull(s.LocationConfirmedAt));
        var edited = await Service(fresh).UpdateDraftAsync(created.Request.Id, Update(reopened));
        Assert.Equal(120m, edited.Request.TotalWeightKg); // not multiplied by Quantity=10
        Assert.Equal(reopened.CargoLots.Single().PickupStopId, edited.CargoLots.Single().PickupStopId);
        var submitted = await Service(fresh).SubmitAsync(created.Request.Id, new() { RowVersion = edited.Request.RowVersion });
        Assert.Equal("PendingReview", submitted.Request.Status);
        await Assert.ThrowsAsync<ConflictException>(() => Service(fresh).UpdateDraftAsync(created.Request.Id, Update(submitted)));
        await Assert.ThrowsAsync<ConflictException>(() => Service(fresh).SubmitAsync(created.Request.Id, new() { RowVersion = submitted.Request.RowVersion }));
    }

    [Log21PostgreSqlFact]
    public async Task TwoWriters_WithSameVersion_OnlyOneCommits()
    {
        var customer = await Customer(); await using var setup = Db();
        var created = await Service(setup).CreateDraftAsync(Input(customer));
        await using var first = Db(); await using var second = Db();
        async Task<bool> Save(LogisticsDbContext db, decimal weight)
        {
            try { await Service(db).UpdateDraftAsync(created.Request.Id, Update(created, weight)); return true; }
            catch (ConflictException) { return false; }
        }
        var results = await Task.WhenAll(Save(first, 120m), Save(second, 130m));
        Assert.Single(results, r => r);
        await using var check = Db(); var latest = await new TransportRequestReadService(check).GetByIdAsync(created.Request.Id);
        Assert.Contains(latest.Request.TotalWeightKg, new[] { 120m, 130m });
    }

    [Log21PostgreSqlFact]
    public async Task ConcurrentSubmit_OnlyOneCommits()
    {
        var customer = await Customer(); await using var setup = Db();
        var created = await Service(setup).CreateDraftAsync(Input(customer));
        await using var first = Db(); await using var second = Db();
        async Task<bool> Submit(LogisticsDbContext db)
        {
            try { await Service(db).SubmitAsync(created.Request.Id, new() { RowVersion = created.Request.RowVersion }); return true; }
            catch (ConflictException) { return false; }
        }
        Assert.Single(await Task.WhenAll(Submit(first), Submit(second)), r => r);
    }

    private sealed class FailingRead : ITransportRequestReadService
    {
        public long SavedId { get; private set; }
        public Task<TransportRequestDetailResponse> GetByIdAsync(long id, CancellationToken token = default)
        { SavedId = id; throw new IOException("Injected read failure before transaction commit"); }
        public Task<IReadOnlyList<TransportRequestSummaryResponse>> GetListAsync(CancellationToken token = default) => throw new NotSupportedException();
        public Task<TransportRequestPageResponse> GetPageAsync(TransportRequestListQuery query, CancellationToken token = default) => throw new NotSupportedException();
    }
    [Log21PostgreSqlFact]
    public async Task FailureAfterAllWrites_RollsBackRootStopsAndLots()
    {
        var customer = await Customer(); var failing = new FailingRead();
        await using (var db = Db()) await Assert.ThrowsAsync<IOException>(() => Service(db, failing).CreateDraftAsync(Input(customer)));
        await using var check = Db();
        Assert.True(failing.SavedId > 0);
        Assert.False(await check.TransportRequests.AnyAsync(r => r.Id == failing.SavedId));
        Assert.False(await check.RequestStops.AnyAsync(s => s.RequestId == failing.SavedId));
        Assert.False(await check.CargoLots.AnyAsync(l => l.RequestId == failing.SavedId));
    }

    [Log21PostgreSqlFact]
    public async Task UnverifiedCustomer_IsRejectedAndNothingIsSaved()
    {
        var customer = await Customer(false); await using var db = Db();
        await Assert.ThrowsAsync<BadRequestException>(() => Service(db).CreateDraftAsync(Input(customer)));
        await using var check = Db(); Assert.False(await check.TransportRequests.AnyAsync(r => r.CustomerId == customer));
    }

    [Log21PostgreSqlFact]
    public async Task FailureDuringUpdate_RestoresOriginalChildrenAndVersion()
    {
        var customer = await Customer(); TransportRequestDetailResponse created;
        await using (var db = Db()) created = await Service(db).CreateDraftAsync(Input(customer));
        await using (var db = Db()) await Assert.ThrowsAsync<IOException>(() => Service(db, new FailingRead()).UpdateDraftAsync(created.Request.Id, Update(created, 999m)));
        await using var check = Db(); var latest = await new TransportRequestReadService(check).GetByIdAsync(created.Request.Id);
        Assert.Equal(created.Request.RowVersion, latest.Request.RowVersion);
        Assert.Equal(created.CargoLots.Single().WeightKg, latest.CargoLots.Single().WeightKg);
        Assert.Equal(created.Stops.Select(s => s.Id), latest.Stops.Select(s => s.Id));
    }

    [Log21PostgreSqlFact]
    public async Task UpdateVersusSubmit_WithSameVersion_OneOperationWins()
    {
        var customer = await Customer(); await using var setup = Db();
        var created = await Service(setup).CreateDraftAsync(Input(customer));
        await using var editor = Db(); await using var sender = Db();
        async Task<bool> Edit()
        {
            try { await Service(editor).UpdateDraftAsync(created.Request.Id, Update(created)); return true; }
            catch (ConflictException) { return false; }
        }
        async Task<bool> Submit()
        {
            try { await Service(sender).SubmitAsync(created.Request.Id, new() { RowVersion = created.Request.RowVersion }); return true; }
            catch (ConflictException) { return false; }
        }
        Assert.Single(await Task.WhenAll(Edit(), Submit()), r => r);
    }

    [Log21PostgreSqlFact]
    public async Task UnconfirmedCoordinates_CannotSubmit()
    {
        var customer = await Customer(); await using var db = Db();
        var created = await Service(db).CreateDraftAsync(Input(customer, false));
        await Assert.ThrowsAsync<ValidationException>(() => Service(db).SubmitAsync(created.Request.Id, new() { RowVersion = created.Request.RowVersion }));
        await using var check = Db(); Assert.Equal("Draft", (await new TransportRequestReadService(check).GetByIdAsync(created.Request.Id)).Request.Status);
    }
}
