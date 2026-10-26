using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.TransportRequests;
using Logistics.Infrastructure.Customers;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.IntegrationTests.TransportRequests;

public sealed partial class TransportRequestPostgreSqlTests
{
    [Log21PostgreSqlFact]
    public async Task Excel_ImportCreateReopenUpdateSubmit_UsesExistingAggregateAndGuards()
    {
        var customerId = await Customer();
        await using var db = Db();
        var customer = await db.Customers.AsNoTracking().SingleAsync(c => c.Id == customerId);
        using var workbook = ExcelWorkbooks.Valid(); workbook.Worksheet("Yêu cầu").Cell(2, 2).Value = customer.CustomerCode;
        using var stream = ExcelWorkbooks.Save(workbook);
        var customers = new CustomerService(db, new(), Options.Create(new CustomerEmailVerificationOptions
        { VerificationUrl = "https://example.invalid/verify", TokenLifetimeHours = 24 }), TimeProvider.System, new NoMail());
        var importer = new TransportRequestExcelImportService(new(TimeProvider.System), db, customers);
        var before = await db.TransportRequests.CountAsync();
        var imported = await importer.ImportAsync(stream);
        Assert.False(imported.HasErrors); Assert.Equal(customerId, imported.Customer!.Id);
        Assert.Equal(before, await db.TransportRequests.CountAsync());
        Assert.Empty(db.ChangeTracker.Entries());
        var create = new CreateTransportRequestDraftRequest
        {
            SourceType = imported.Source, CustomerId = imported.Customer.Id,
            Stops = imported.Stops.Select(s => new RequestStopInput
            {
                ClientKey = s.ClientKey, StopType = s.StopType!, SequenceNumber = s.SequenceNumber!.Value,
                ContactName = s.ContactName!, ContactPhone = s.ContactPhone!, Address = s.Address!,
                Latitude = 10.77m, Longitude = 106.69m,
                LocationConfirmationToken = Receipts().Confirm(new() { ClientKey = s.ClientKey,
                    Address = s.Address!, Latitude = 10.77m, Longitude = 106.69m }).Token
            }).ToList(),
            CargoLots = imported.CargoLots.Select(l => new CargoLotInput
            {
                ClientKey = l.ClientKey, CargoName = l.CargoName!, Unit = l.Unit!, Quantity = l.Quantity, WeightKg = l.WeightKg,
                PickupStopKey = l.PickupStopKey!.Value, DeliveryStopKey = l.DeliveryStopKey!.Value
            }).ToList()
        };
        var created = await Service(db).CreateDraftAsync(create);
        Assert.Equal("Excel", created.Request.SourceType); Assert.Equal(200, created.Request.TotalWeightKg);
        await using var fresh = Db(); var read = new TransportRequestReadService(fresh);
        var reopened = await read.GetByIdAsync(created.Request.Id);
        Assert.Equal("Excel", reopened.Request.SourceType);
        Assert.Equal(3, reopened.Stops.Count); Assert.Equal(2, reopened.CargoLots.Count);
        Assert.Single(reopened.CargoLots.Select(l => l.PickupStopId).Distinct());
        var updated = await Service(fresh).UpdateDraftAsync(created.Request.Id, Update(reopened));
        Assert.Equal("Excel", updated.Request.SourceType);
        await Assert.ThrowsAsync<ConflictException>(() => Service(fresh).UpdateDraftAsync(created.Request.Id, Update(reopened)));
        var submitted = await Service(fresh).SubmitAsync(created.Request.Id, new() { RowVersion = updated.Request.RowVersion });
        Assert.Equal("Excel", submitted.Request.SourceType); Assert.Equal("PendingReview", submitted.Request.Status);
    }

    [Log21PostgreSqlFact]
    public async Task Excel_NoReceiptAndChangedCustomerAreStillBlocked()
    {
        var customerId = await Customer(); await using var db = Db(); var input = Input(customerId, false);
        var created = await Service(db).CreateDraftAsync(new() { SourceType = "Excel", CustomerId = customerId,
            Stops = input.Stops, CargoLots = input.CargoLots });
        await Assert.ThrowsAsync<ValidationException>(() => Service(db).SubmitAsync(created.Request.Id, new() { RowVersion = created.Request.RowVersion }));
        await db.Customers.Where(c => c.Id == customerId).ExecuteUpdateAsync(s => s.SetProperty(c => c.IsActive, false));
        await Assert.ThrowsAsync<BadRequestException>(() => Service(db).UpdateDraftAsync(created.Request.Id, Update(created)));
        await Assert.ThrowsAsync<BadRequestException>(() => Service(db).SubmitAsync(created.Request.Id, new() { RowVersion = created.Request.RowVersion }));
    }
}
