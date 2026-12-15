using Logistics.Application.Abstractions.Email;
using Logistics.Application.AiAssistant;
using Logistics.Application.Geospatial;
using Logistics.Application.Staff;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Mcp;
using Logistics.Infrastructure.Authentication;
using Logistics.Infrastructure.Customers;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class Log36PostgreSqlFactAttribute : FactAttribute
{
    public Log36PostgreSqlFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("LOGISTICS_LOG36_DISPOSABLE") != "1") Skip = "Requires dedicated loopback LOG-36 PostgreSQL cluster on 55436.";
    }
}

public sealed class Log36PostgreSqlTheoryAttribute : TheoryAttribute
{
    public Log36PostgreSqlTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("LOGISTICS_LOG36_DISPOSABLE") != "1") Skip = "Requires dedicated loopback LOG-36 PostgreSQL cluster on 55436.";
    }
}

public sealed class AiPostgreSqlFixture : IAsyncLifetime
{
    internal static string DatabaseName => Environment.GetEnvironmentVariable("LOGISTICS_LOG36_DATABASE_NAME") ?? "log36_ai_managed_tests";
    internal static string Connection => AiTestDatabase.ConnectionFor(DatabaseName);
    internal long AdminId { get; private set; }
    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("LOGISTICS_LOG36_DISPOSABLE") != "1") return;
        AdminId = await AiTestDatabase.InitializeAsync(DatabaseName);
    }
    public Task DisposeAsync() => Task.CompletedTask;
    internal LogisticsDbContext Db() => new(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).Options);
    internal async Task<long> CustomerAsync()
    {
        await using var connection = new NpgsqlConnection(Connection); await connection.OpenAsync();
        var code = "AI" + Guid.NewGuid().ToString("N")[..12];
        await using var command = new NpgsqlCommand("""
            INSERT INTO customers(customer_code,customer_name,customer_type,phone,email,email_verified_at)
            VALUES(@code,'Khách AI trùng tên','INDIVIDUAL','0901234567',@email,CURRENT_TIMESTAMP) RETURNING customer_id
            """, connection);
        command.Parameters.AddWithValue("code", code); command.Parameters.AddWithValue("email", code + "@example.invalid");
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
    internal AiAssistantService Service(LogisticsDbContext db, IAiModel model, Actor? actor = null, IRoutingService? routes = null,
        IGeocodingService? geocoding = null, TimeProvider? testClock = null,
        IRouteCostMatrixService? matrix = null, IServiceAreaValidator? area = null,
        Logistics.Application.Trips.CompanyHandoverOptions? depot = null)
        => Services(db, model, actor ?? new Actor(AdminId), routes, geocoding, testClock, matrix, area, depot).Assistant;
    internal AiAssistantService HttpService(LogisticsDbContext db, IAiModel model, IStaffWorkflowActor actor)
        => Services(db, model, actor, null).Assistant;
    internal (AiAssistantService Assistant, Logistics.Application.TransportRequests.ITransportRequestWriteService Writer) Services(
        LogisticsDbContext db, IAiModel model, IStaffWorkflowActor actor, IRoutingService? routes,
        IGeocodingService? geocoding = null, TimeProvider? testClock = null,
        IRouteCostMatrixService? matrix = null, IServiceAreaValidator? area = null,
        Logistics.Application.Trips.CompanyHandoverOptions? depot = null)
    {
        area ??= new Area(); var clock = testClock ?? TimeProvider.System;
        var customer = new CustomerService(db, new(), Options.Create(new CustomerEmailVerificationOptions()), clock, new NoEmail(), actor);
        var reader = new TransportRequestReadService(db, clock, actor);
        var locations = Locations();
        var writer = new TransportRequestWriteService(db, customer, reader, area, clock, locations, actor);
        var options = Options.Create(new AiAssistantOptions { Enabled = true, ApiKey = "fixture-placeholder-only" });
        var routing = routes ?? new Routes();
        var suggestion = new RouteSuggestionService(matrix ?? new Matrix(), routing, area, new PrecedenceRouteSolver(), new RouteSuggestionOptions(),
            depot is null ? null : new CompanyDepotSource(depot));
        return (new(db, actor, options, clock, new LogisticsMcpSessionFactory(), new(model), new(options), reader, customer,
            writer, locations, new Logistics.Infrastructure.Trips.TripPlanningService(db, routing, clock, depot is null ? null : Options.Create(depot)), geocoding ?? new Geocoder(), area, suggestion), writer);
    }
    internal static RequestLocationConfirmationService Locations() => new(Options.Create(new JwtOptions { SigningKey = new string('f', 64) }), new Area(), TimeProvider.System);
    internal static CreateTransportRequestDraftRequest Payload(long customer, decimal weight = 500, bool confirmed = true)
    {
        var pickup = Guid.NewGuid(); var delivery = Guid.NewGuid();
        RequestStopInput Stop(Guid key, string kind, int sequence)
        {
            var address = kind + " fixture address";
            var receipt = confirmed ? Locations().Confirm(new() { ClientKey = key, Address = address, Latitude = 10.77m, Longitude = 106.69m }).Token : null;
            return new() { HandlingProvider = "CUSTOMER", ClientKey = key, StopType = kind, SequenceNumber = sequence, Address = address, ContactName = "Fixture contact",
                ContactPhone = "0901234567", Latitude = 10.77m, Longitude = 106.69m, LocationConfirmationToken = receipt };
        }
        return new() { CustomerId = customer, Stops = [Stop(pickup, "PICKUP", 1), Stop(delivery, "DELIVERY", 2)],
            CargoLots = [new() { CargoName = "Fixture cargo", Unit = "Box", Quantity = 9, WeightKg = weight,
                PickupStopKey = pickup, DeliveryStopKey = delivery }] };
    }
    internal sealed record Actor(long? AccountId, AccountRole? Role = AccountRole.Admin) : IStaffWorkflowActor;
    private sealed class NoEmail : IEmailSender
    {
        public Task SendAsync(string recipientEmail, string subject, string htmlBody, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Email is forbidden in AI fixtures.");
    }
    private sealed class Area : IServiceAreaValidator
    {
        public ServiceAreaResult Validate(GeoCoordinate coordinate) => new(coordinate, true, null, "fixture");
    }
    internal sealed class Routes : IRoutingService
    {
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> coordinates, CancellationToken ct)
            => Task.FromResult(new RouteCalculationResult((coordinates.Count - 1) * 1000, (coordinates.Count - 1) * 60, coordinates)
                { Legs = Enumerable.Range(1, coordinates.Count - 1).Select(_ => new RouteLegResult(1000, 60)).ToArray() });
    }
    private sealed class Matrix : IRouteCostMatrixService
    {
        public Task<RouteCostMatrix> GetAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken ct)
        {
            double?[][] Grid(double value) => Enumerable.Range(0, points.Count).Select(i =>
                Enumerable.Range(0, points.Count).Select(j => (double?)(i == j ? 0 : value)).ToArray()).ToArray();
            return Task.FromResult(new RouteCostMatrix(Grid(60), Grid(1000)));
        }
    }

    private sealed class Geocoder : IGeocodingService
    {
        public Task<IReadOnlyList<GeocodingResult>> GeocodeAsync(string address, CancellationToken ct) => Task.FromResult<IReadOnlyList<GeocodingResult>>([]);
    }
}
