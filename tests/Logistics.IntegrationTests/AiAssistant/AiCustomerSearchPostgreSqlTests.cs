using System.Text.Json.Nodes;
using Logistics.Application.Abstractions.Email;
using Logistics.Application.AiAssistant;
using Logistics.Application.Geospatial;
using Logistics.Application.Staff;
using Logistics.Application.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Mcp;
using Logistics.Infrastructure.Authentication;
using Logistics.Infrastructure.Customers;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class AiCustomerSearchPostgreSqlTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private sealed class ScriptModel(Func<int, JsonArray, JsonObject> script) : IAiModel
    {
        public int Calls { get; private set; }

        public Task<AiModelReply> GenerateAsync(
            string system,
            JsonArray contents,
            IReadOnlyList<AiToolDefinition> tools,
            CancellationToken ct)
            => Task.FromResult(new AiModelReply(script(++Calls, contents), null, null));
    }

    private sealed record Actor(long? AccountId, AccountRole? Role = AccountRole.Admin) : IStaffWorkflowActor;

    private sealed class NoEmail : IEmailSender
    {
        public Task SendAsync(string recipientEmail, string subject, string htmlBody, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Email is forbidden in AI search tests.");
    }

    private sealed class AlwaysInArea : IServiceAreaValidator
    {
        public ServiceAreaResult Validate(GeoCoordinate coordinate) => new(coordinate, true, null, "fixture");
    }

    private sealed class StubRouting : IRoutingService
    {
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> coordinates, CancellationToken ct)
            => Task.FromResult(new RouteCalculationResult((coordinates.Count - 1) * 1000, (coordinates.Count - 1) * 60, coordinates)
            {
                Legs = Enumerable.Range(1, coordinates.Count - 1).Select(_ => new RouteLegResult(1000, 60)).ToArray()
            });
    }

    private sealed class StubMatrix : IRouteCostMatrixService
    {
        public Task<RouteCostMatrix> GetAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken ct)
        {
            double?[][] Grid(double value) => Enumerable.Range(0, points.Count)
                .Select(i => Enumerable.Range(0, points.Count).Select(j => (double?)(i == j ? 0 : value)).ToArray())
                .ToArray();
            return Task.FromResult(new RouteCostMatrix(Grid(60), Grid(1000)));
        }
    }

    private sealed class StubGeocoder : IGeocodingService
    {
        public Task<IReadOnlyList<GeocodingResult>> GeocodeAsync(string address, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<GeocodingResult>>([]);
    }

    private static LogisticsDbContext CreateContext(string connectionString)
        => new(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connectionString).Options);

    private static AiAssistantService CreateService(LogisticsDbContext db, long adminId, IAiModel model)
    {
        var actor = new Actor(adminId);
        var area = new AlwaysInArea();
        var clock = TimeProvider.System;
        var customer = new CustomerService(db, new(), Options.Create(new CustomerEmailVerificationOptions()), clock, new NoEmail(), actor);
        var reader = new TransportRequestReadService(db, clock, actor);
        var locations = new RequestLocationConfirmationService(Options.Create(new JwtOptions { SigningKey = new string('f', 64) }), area, clock);
        var writer = new TransportRequestWriteService(db, customer, reader, area, clock, locations, actor);
        var options = Options.Create(new AiAssistantOptions { Enabled = true, ApiKey = "fixture-placeholder-only" });
        var routing = new StubRouting();
        var suggestion = new RouteSuggestionService(new StubMatrix(), routing, area, new PrecedenceRouteSolver(), new RouteSuggestionOptions());

        return new AiAssistantService(
            db,
            actor,
            options,
            clock,
            new LogisticsMcpSessionFactory(),
            new(model),
            new(options),
            reader,
            customer,
            writer,
            locations,
            new TripPlanningService(db, routing, clock),
            new StubGeocoder(),
            area,
            suggestion);
    }

    private static async Task<long> SeedFixtureAsync(string connectionString)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();

        await using var adminCmd = new NpgsqlCommand("""
            INSERT INTO accounts(username, password_hash, role, status, must_change_password)
            VALUES ('ai-search-admin', repeat('x', 60), 'ADMIN', 'ACTIVE', false)
            RETURNING account_id
            """, conn);
        var adminId = Convert.ToInt64(await adminCmd.ExecuteScalarAsync());

        async Task InsertCustomer(string code, string name, string email)
        {
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO customers(customer_code, customer_name, customer_type, phone, email, email_verified_at, is_active)
                VALUES (@code, @name, 'INDIVIDUAL', '0901234567', @email, CURRENT_TIMESTAMP, true)
                """, conn);
            cmd.Parameters.AddWithValue("code", code);
            cmd.Parameters.AddWithValue("name", name);
            cmd.Parameters.AddWithValue("email", email);
            await cmd.ExecuteNonQueryAsync();
        }

        await InsertCustomer("CUST-VN-01", "NGUYỄN VĂN ẢNH", "vn01@example.invalid");
        await InsertCustomer("CUST-VN-02", "ĐẶNG HOÀNG ÂN", "vn02@example.invalid");
        await InsertCustomer("CUST-VN-03", "đặng minh tâm", "vn03@example.invalid");
        await InsertCustomer("CUST-WILD-01", "Công ty 100% Xanh", "wild01@example.invalid");
        await InsertCustomer("CUST-WILD-02", "Công ty 1000 Xanh", "wild02@example.invalid");
        await InsertCustomer("CUST-WILD-03", "Kho_A_1", "wild03@example.invalid");
        await InsertCustomer("CUST-WILD-04", "KhoXAX1", "wild04@example.invalid");
        await InsertCustomer("CUST-WILD-05", @"Đơn vị A\B", "wild05@example.invalid");

        for (var i = 1; i <= 12; i++)
        {
            await InsertCustomer($"PGS-{i:D2}", $"Khách Phân Trang {i:D2}", $"pgs{i:D2}@example.invalid");
        }

        return adminId;
    }

    private static JsonObject CallSearch(string id, string query, int page = 1, string purpose = "Lookup")
        => new()
        {
            ["role"] = "model",
            ["parts"] = new JsonArray(new JsonObject
            {
                ["functionCall"] = new JsonObject
                {
                    ["id"] = id,
                    ["name"] = "search_customers",
                    ["args"] = new JsonObject
                    {
                        ["query"] = query,
                        ["page"] = page,
                        ["purpose"] = purpose
                    }
                }
            })
        };

    private static JsonObject ReplyText(string text)
        => new()
        {
            ["role"] = "model",
            ["parts"] = new JsonArray(new JsonObject { ["text"] = text })
        };

    private static JsonObject LatestSearchResponse(JsonArray contents)
        => contents[^1]!["parts"]![0]!["functionResponse"]!["response"]!.AsObject();

    private static string[] CustomerCodes(JsonObject response)
        => response["customers"]!.AsArray()
            .Select(item => item!["code"]!.GetValue<string>())
            .ToArray();

    [DbUpFact]
    public async Task SearchCustomersMatchesVietnameseDiacriticsCodeNameAndTrimmedInput()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var adminId = await SeedFixtureAsync(owned.ConnectionString);

        string[] trimmedMatches = [];
        string[] lowerDiacriticMatches = [];
        string[] upperDiacriticMatches = [];
        string[] codeMatches = [];

        var model = new ScriptModel((round, contents) =>
        {
            switch (round)
            {
                case 1:
                    return CallSearch("c1", "  nguyễn văn ảnh  ");
                case 2:
                    trimmedMatches = CustomerCodes(LatestSearchResponse(contents));
                    return CallSearch("c2", "đặng");
                case 3:
                    lowerDiacriticMatches = CustomerCodes(LatestSearchResponse(contents));
                    return CallSearch("c3", "ĐẶNG");
                case 4:
                    upperDiacriticMatches = CustomerCodes(LatestSearchResponse(contents));
                    return CallSearch("c4", "cust-vn-01");
                default:
                    codeMatches = CustomerCodes(LatestSearchResponse(contents));
                    return ReplyText("Đã kiểm tra tìm kiếm khách hàng tiếng Việt.");
            }
        });

        await using var db = CreateContext(owned.ConnectionString);
        var service = CreateService(db, adminId, model);
        var conversation = await service.StartAsync(new(), None);
        await service.ChatAsync(conversation.Id, new(Guid.NewGuid(), conversation.Version, "Tìm khách tiếng Việt"), None);

        Assert.Equal(["CUST-VN-01"], trimmedMatches);
        Assert.Equal(["CUST-VN-02", "CUST-VN-03"], lowerDiacriticMatches);
        Assert.Equal(["CUST-VN-02", "CUST-VN-03"], upperDiacriticMatches);
        Assert.Equal(["CUST-VN-01"], codeMatches);
    }

    [DbUpFact]
    public async Task SearchCustomersTreatsWildcardCharactersLiterally()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var adminId = await SeedFixtureAsync(owned.ConnectionString);

        string[] percentMatches = [];
        string[] underscoreMatches = [];
        string[] backslashMatches = [];

        var model = new ScriptModel((round, contents) =>
        {
            switch (round)
            {
                case 1:
                    return CallSearch("w1", "100%");
                case 2:
                    percentMatches = CustomerCodes(LatestSearchResponse(contents));
                    return CallSearch("w2", "kho_a_");
                case 3:
                    underscoreMatches = CustomerCodes(LatestSearchResponse(contents));
                    return CallSearch("w3", @"a\b");
                default:
                    backslashMatches = CustomerCodes(LatestSearchResponse(contents));
                    return ReplyText("Đã kiểm tra ký tự đặc biệt.");
            }
        });

        await using var db = CreateContext(owned.ConnectionString);
        var service = CreateService(db, adminId, model);
        var conversation = await service.StartAsync(new(), None);
        await service.ChatAsync(conversation.Id, new(Guid.NewGuid(), conversation.Version, "Tìm khách có ký tự đặc biệt"), None);

        Assert.Equal(["CUST-WILD-01"], percentMatches);
        Assert.Equal(["CUST-WILD-03"], underscoreMatches);
        Assert.Equal(["CUST-WILD-05"], backslashMatches);
    }

    [DbUpFact]
    public async Task SearchCustomersPaginatesWithElevenRowLookahead()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var adminId = await SeedFixtureAsync(owned.ConnectionString);

        string[] page1Codes = [];
        bool? page1HasMore = null;
        string[] page2Codes = [];
        bool? page2HasMore = null;

        var model = new ScriptModel((round, contents) =>
        {
            switch (round)
            {
                case 1:
                    return CallSearch("p1", "khách phân trang", page: 1);
                case 2:
                {
                    var res = LatestSearchResponse(contents);
                    page1Codes = CustomerCodes(res);
                    page1HasMore = res["hasMore"]!.GetValue<bool>();
                    return CallSearch("p2", "khách phân trang", page: 2);
                }
                default:
                {
                    var res = LatestSearchResponse(contents);
                    page2Codes = CustomerCodes(res);
                    page2HasMore = res["hasMore"]!.GetValue<bool>();
                    return ReplyText("Đã kiểm tra phân trang.");
                }
            }
        });

        await using var db = CreateContext(owned.ConnectionString);
        var service = CreateService(db, adminId, model);
        var conversation = await service.StartAsync(new(), None);
        await service.ChatAsync(conversation.Id, new(Guid.NewGuid(), conversation.Version, "Phân trang khách hàng"), None);

        Assert.Equal(Enumerable.Range(1, 10).Select(i => $"PGS-{i:D2}").ToArray(), page1Codes);
        Assert.True(page1HasMore);
        Assert.Equal(["PGS-11", "PGS-12"], page2Codes);
        Assert.False(page2HasMore);
    }

    [DbUpFact]
    public async Task SearchCustomersToolBasisInvalidatesReplayWhenMatchingCustomerChanges()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var adminId = await SeedFixtureAsync(owned.ConnectionString);

        bool? firstEligible = null;
        bool? secondEligible = null;

        var model = new ScriptModel((round, contents) =>
        {
            switch (round)
            {
                case 1:
                    return CallSearch("r1", "  nguyễn văn ảnh  ", page: 1, purpose: "Lookup");
                case 2:
                {
                    var first = LatestSearchResponse(contents);
                    firstEligible = first["customers"]![0]!["eligible"]!.GetValue<bool>();

                    using var mutateDb = CreateContext(owned.ConnectionString);
                    var customer = mutateDb.Customers.Single(x => x.CustomerCode == "CUST-VN-01");
                    customer.IsActive = false;
                    customer.EmailVerifiedAt = null;
                    customer.RowVersion++;
                    mutateDb.SaveChanges();

                    return CallSearch("r2", "  nguyễn văn ảnh  ", page: 1, purpose: "Lookup");
                }
                default:
                {
                    var second = LatestSearchResponse(contents);
                    secondEligible = second["customers"]![0]!["eligible"]!.GetValue<bool>();
                    return ReplyText("Đã kiểm tra làm mới cơ sở công cụ.");
                }
            }
        });

        await using var db = CreateContext(owned.ConnectionString);
        var service = CreateService(db, adminId, model);
        var conversation = await service.StartAsync(new(), None);
        await service.ChatAsync(conversation.Id, new(Guid.NewGuid(), conversation.Version, "Tìm khách kiểm tra replay"), None);

        Assert.True(firstEligible);
        Assert.False(secondEligible);
    }
}
