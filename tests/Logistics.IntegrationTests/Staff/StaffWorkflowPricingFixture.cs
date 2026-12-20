using System.Net.Http.Json;
using Logistics.Application.Geospatial;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.Staff;

public sealed partial class StaffWorkflowHttpTests
{
    private static async Task<long> PrepareRouteTariff(Factory factory, HttpClient admin)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var vehicle = new VehicleType { Code = "STAFF-PRICING", Name = "Fixture vehicle", MaximumWeightKg = 10000,
            MaximumVolumeM3 = 1, IsActive = true };
        db.VehicleTypes.Add(vehicle);
        await db.SaveChangesAsync();
        using var response = await admin.PostAsJsonAsync("/api/route-pricing/tariffs", new RouteTariffInput(vehicle.Id,
            DateTimeOffset.UtcNow, [new(100, 100000)], 0) { OperationId = Guid.NewGuid() });
        response.EnsureSuccessStatusCode();
        return vehicle.Id;
    }

    private sealed class StaffTestRouting : IRoutingService
    {
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken ct) =>
            Task.FromResult(new RouteCalculationResult(1000, 300, points)
            {
                Legs = Enumerable.Range(0, points.Count - 1).Select(_ => new RouteLegResult(1000d / (points.Count - 1), 300d / (points.Count - 1))).ToArray()
            });
    }
}
