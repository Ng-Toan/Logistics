using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Logistics.Application.Abstractions.Email;
using Logistics.Application.Authentication;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Geospatial;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Geospatial;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace Logistics.IntegrationTests.Geospatial;

public sealed class GeoApiTests
{
    [Fact]
    public async Task ReverseUsesPhotonAdapterAndSharedCacheWithoutAreaOrRouteCalls()
    {
        using var factory = new GeoFactory(usePhoton: true); using var client = AdminClient(factory);
        for (var i = 0; i < 2; i++)
        {
            using var response = await Post(client, "reverse", "{\"latitude\":10.77,\"longitude\":106.69}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<Logistics.Contracts.Geospatial.GeocodeResponse>();
            Assert.Empty(result!.Candidates);
        }
        Assert.Equal(1, factory.Photon.Calls); Assert.Equal(0, factory.Providers.AreaCalls);
        Assert.Equal(0, factory.Providers.Calls);
    }

    [Theory]
    [InlineData("{}")][InlineData("{\"latitude\":91,\"longitude\":106}")]
    [InlineData("{\"latitude\":10,\"longitude\":181}")]
    public async Task ReverseValidatesBeforeProvider(string body)
    {
        using var factory = new GeoFactory(usePhoton: true); using var client = AdminClient(factory);
        using var response = await Post(client, "reverse", body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode); Assert.Equal(0, factory.Photon.Calls);
    }

    [Theory][InlineData(GeoFailure.Timeout,504)][InlineData(GeoFailure.Connection,502)][InlineData(GeoFailure.InvalidResponse,502)]
    public async Task ReverseUsesSafeExistingProblemDetails(GeoFailure failure,int status)
    {
        using var factory = new GeoFactory(); factory.Providers.Failure = failure; using var client = AdminClient(factory);
        using var response = await Post(client, "reverse", "{\"latitude\":10.77,\"longitude\":106.69}");
        Assert.Equal((HttpStatusCode)status,response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(failure.ToString(),json.RootElement.GetProperty("code").GetString());
    }
    private const string TestKey = "geo-api-tests-only-key-at-least-32-characters";
    private const string Points = "{\"coordinates\":[{\"latitude\":10.7725301,\"longitude\":106.6980365},{\"latitude\":10.9071092,\"longitude\":106.7700918}]}";

    [Fact]
    public async Task GeocodingUsesProcessCacheAcrossRequestsAndSendsSafeTimingHeaders()
    {
        using var factory = new GeoFactory(usePhoton: true);
        using var client = AdminClient(factory);
        using var first = await Post(client, "geocode", "{\"address\":\"  Chợ  Bến Thành \"}");
        using var second = await Post(client, "geocode", "{\"address\":\"Chợ Bến Thành\"}");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode); Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(1, factory.Photon.Calls);
        var miss = string.Join(",", first.Headers.GetValues("Server-Timing"));
        var hit = string.Join(",", second.Headers.GetValues("Server-Timing"));
        Assert.Contains("desc=\"miss\"", miss); Assert.Contains("photon;dur=", miss);
        Assert.Contains("desc=\"hit\"", hit); Assert.DoesNotContain("photon;dur=", hit);
        Assert.DoesNotContain("Chợ", miss); Assert.DoesNotContain(TestKey, miss);
        Assert.Equal(0, factory.Providers.AreaCalls);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
    }

    private static string SuggestionBody(int count = 4) => JsonSerializer.Serialize(new { stops = Enumerable.Range(0, count).Select(i => new
    { id = Guid.NewGuid(), kind = i < 2 ? "Pickup" : "Delivery", coordinate = new { latitude = i == count - 1 ? 10.9071092 : 10.77 + i * .001, longitude = 106.69 + i * .001 } }).ToArray() });

    [Fact]
    public async Task SuggestionEndpointReturnsConfirmedPlansAndIdChecks()
    {
        using var factory = new GeoFactory(); using var client = AdminClient(factory); var body = SuggestionBody();
        using var response = await Post(client, "routes/suggest", body); Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()); var r = json.RootElement;
        Assert.False(r.GetProperty("isImproved").GetBoolean()); Assert.Equal(0, r.GetProperty("durationDeltaSeconds").GetDouble());
        Assert.Equal(4, r.GetProperty("originalOrder").GetArrayLength());
        Assert.Equal(r.GetProperty("originalOrder").GetRawText(), r.GetProperty("proposedOrder").GetRawText());
        var checks = r.GetProperty("proposedAreaChecks"); Assert.Equal(4, checks.GetArrayLength());
        Assert.Equal(r.GetProperty("proposedOrder")[3].GetString(), checks[3].GetProperty("id").GetString());
        Assert.False(checks[3].GetProperty("check").GetProperty("isInServiceArea").GetBoolean());
        Assert.Equal("LineString", r.GetProperty("originalRoute").GetProperty("geometry").GetProperty("type").GetString());
        foreach (var name in new[] { "originalRoute", "proposedRoute" })
        {
            var route = r.GetProperty(name); var legs = route.GetProperty("legs"); Assert.Equal(3, legs.GetArrayLength());
            Assert.Equal(route.GetProperty("distanceMeters").GetDouble(), legs.EnumerateArray().Sum(l => l.GetProperty("distanceMeters").GetDouble()), 6);
            Assert.Equal(2, legs[2].GetProperty("fromIndex").GetInt32()); Assert.Equal(3, legs[2].GetProperty("toIndex").GetInt32());
        }
    }

    [Fact]
    public async Task SuggestionRejectsInvalidAndOverLimitRequestsBeforeProvider()
    {
        using var factory = new GeoFactory(); using var client = AdminClient(factory);
        foreach (var body in new[] { "{}", "{\"stops\":[]}", SuggestionBody(51), "{\"stops\":[null,null]}" })
        { using var response = await Post(client, "routes/suggest", body); Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode); }
        Assert.Equal(0, factory.Providers.Calls);
    }

    [Theory] [InlineData(GeoFailure.NoRoute, 422)] [InlineData(GeoFailure.Timeout, 504)] [InlineData(GeoFailure.Connection, 502)]
    public async Task SuggestionUsesExistingSafeProblemDetails(GeoFailure failure, int status)
    {
        using var factory = new GeoFactory(); factory.Providers.Failure = failure; using var client = AdminClient(factory);
        using var response = await Post(client, "routes/suggest", SuggestionBody()); Assert.Equal((HttpStatusCode)status, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()); Assert.Equal(failure.ToString(), json.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("geocode")]
    [InlineData("reverse")]
    [InlineData("routes")]
    [InlineData("routes/suggest")]
    [InlineData("service-area/validate")]
    public async Task EveryEndpoint_RequiresAdminAccessToken(string endpoint)
    {
        using var factory = new GeoFactory();
        using var client = factory.CreateClient();
        foreach (var (token, expected) in new (string? Token, HttpStatusCode Expected)[]
        {
            (null, HttpStatusCode.Unauthorized),
            ("invalid-jwt", HttpStatusCode.Unauthorized),
            (factory.Token(factory.Driver), HttpStatusCode.Forbidden),
            (factory.Token(factory.TemporaryDriver, passwordChangeOnly: true), HttpStatusCode.Forbidden),
            (factory.Token(factory.Admin, passwordChangeOnly: true), HttpStatusCode.Unauthorized),
            (RewriteToken(factory.Token(factory.Admin), claims => claims.Select(claim =>
                claim.Type == "token_purpose" ? new Claim("token_purpose", "refresh") : claim)), HttpStatusCode.Forbidden)
        })
        {
            client.DefaultRequestHeaders.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
            using var response = await Post(client, endpoint, "{}");
            Assert.Equal(expected, response.StatusCode);
        }
        Assert.Equal(0, factory.Providers.Calls);
        Assert.Equal(0, factory.Providers.AreaCalls);
        Assert.Equal(0, factory.Providers.MatrixCalls);
        Assert.Equal(0, factory.Photon.Calls);
    }

    [Theory]
    [InlineData("geocode")]
    [InlineData("routes")]
    [InlineData("routes/suggest")]
    [InlineData("service-area/validate")]
    public async Task InvalidAccountTokens_Return401BeforeCallingProvider(string endpoint)
    {
        using var factory = new GeoFactory();
        using var client = factory.CreateClient();
        var validToken = factory.Token(factory.Admin);
        var missingId = RewriteToken(validToken, claims => claims.Where(claim =>
            claim.Type != JwtRegisteredClaimNames.Sub && claim.Type != ClaimTypes.NameIdentifier));
        var wrongStamp = RewriteToken(validToken, claims => claims.Select(claim =>
            claim.Type == AccountCredentialStamp.ClaimType ? new Claim(claim.Type, "wrong-stamp") : claim));
        var missingStamp = RewriteToken(validToken, claims => claims.Where(claim => claim.Type != AccountCredentialStamp.ClaimType));
        var invalidId = RewriteToken(validToken, claims => claims.Select(claim =>
            claim.Type == JwtRegisteredClaimNames.Sub || claim.Type == ClaimTypes.NameIdentifier ? new Claim(claim.Type, "invalid-id") : claim));
        var wrongSignature = RewriteToken(validToken, claims => claims, signingKey: new string('x', 48));
        var expired = RewriteToken(validToken, claims => claims, expires: DateTime.UtcNow.AddMinutes(-1));

        foreach (var token in new[] { missingId, invalidId, missingStamp, wrongStamp, wrongSignature, expired,
            factory.Token(factory.TemporaryDriver),
            factory.Token(factory.ExpiredTemporaryDriver, passwordChangeOnly: true) })
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await Post(client, endpoint, "{}");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        // A token issued before locking/deleting an account must also stop working.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            var admin = await db.Accounts.SingleAsync(account => account.Id == factory.Admin.Id);
            admin.Status = AccountStatus.Locked;
            await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", validToken);
        using var locked = await Post(client, endpoint, "{}");
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            db.Accounts.Remove(await db.Accounts.SingleAsync(account => account.Id == factory.Admin.Id));
            await db.SaveChangesAsync();
        }
        using var deleted = await Post(client, endpoint, "{}");
        Assert.Equal(HttpStatusCode.Unauthorized, deleted.StatusCode);
        Assert.Equal(0, factory.Providers.Calls);
        Assert.Equal(0, factory.Providers.AreaCalls);
        Assert.Equal(0, factory.Providers.MatrixCalls);
        Assert.Equal(0, factory.Photon.Calls);
    }

    [Fact]
    public async Task ValidAdminToken_CallsProvider()
    {
        using var factory = new GeoFactory();
        using var client = AdminClient(factory);
        using var response = await Post(client, "geocode", "{\"address\":\"Chợ Bến Thành\"}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, factory.Providers.Calls);
    }

    [Theory]
    [InlineData("geocode", "{}")]
    [InlineData("geocode", "{\"address\":\"   \"}")]
    [InlineData("routes", "{}")]
    [InlineData("routes", "{\"coordinates\":[]}")]
    [InlineData("routes", "{\"coordinates\":[{\"latitude\":1,\"longitude\":2}]}")]
    [InlineData("routes", "{\"coordinates\":[null,null]}")]
    [InlineData("routes", "{\"coordinates\":[{\"latitude\":91,\"longitude\":0},{\"latitude\":0,\"longitude\":181}]}")]
    [InlineData("routes", "{\"coordinates\":[{\"latitude\":0},{\"latitude\":0,\"longitude\":0}]}")]
    [InlineData("service-area/validate", "{\"latitude\":1}")]
    [InlineData("service-area/validate", "{\"latitude\":91,\"longitude\":0}")]
    [InlineData("service-area/validate", "{\"latitude\":\"NaN\",\"longitude\":0}")]
    public async Task InvalidInput_Returns400BeforeCallingProvider(string endpoint, string body)
    {
        using var factory = new GeoFactory();
        using var client = AdminClient(factory);
        using var response = await Post(client, endpoint, body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, factory.Providers.Calls);
    }

    [Fact]
    public async Task RoutesRetainGroupInputOrderAndOneAreaCheckPerDuplicateOccurrence()
    {
        using var factory = new GeoFactory(); using var client = AdminClient(factory);
        const string body = "{\"coordinates\":[{\"latitude\":10.7725301,\"longitude\":106.6980365},{\"latitude\":10.78,\"longitude\":106.70},{\"latitude\":10.7725301,\"longitude\":106.6980365},{\"latitude\":10.9071092,\"longitude\":106.7700918}]}";
        using var response = await Post(client, "routes", body); Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new[] { 10.7725301, 10.78, 10.7725301, 10.9071092 }, factory.Providers.LastCoordinates!.Select(p => p.Latitude));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var checks = json.RootElement.GetProperty("serviceAreaChecks"); Assert.Equal(4, checks.GetArrayLength());
        Assert.Equal(checks[0].GetProperty("coordinate").GetRawText(), checks[2].GetProperty("coordinate").GetRawText());
        Assert.Equal(checks[0].GetProperty("isInServiceArea").GetBoolean(), checks[2].GetProperty("isInServiceArea").GetBoolean());
        Assert.False(checks[3].GetProperty("isInServiceArea").GetBoolean());
    }

    [Fact]
    public async Task ValidRequests_ReturnCandidatesAndGeometryAndAllowOutsidePoints()
    {
        using var factory = new GeoFactory();
        using var client = AdminClient(factory);
        using var geocode = await Post(client, "geocode", "{\"address\":\"Chợ Bến Thành\"}");
        Assert.Equal(HttpStatusCode.OK, geocode.StatusCode);
        using var candidates = JsonDocument.Parse(await geocode.Content.ReadAsStringAsync());
        Assert.Equal("Chợ Bến Thành", candidates.RootElement.GetProperty("candidates")[0].GetProperty("displayName").GetString());
        using var route = await Post(client, "routes", Points);
        Assert.Equal(HttpStatusCode.OK, route.StatusCode);
        using var json = JsonDocument.Parse(await route.Content.ReadAsStringAsync());
        Assert.Equal(1000, json.RootElement.GetProperty("distanceMeters").GetDouble());
        Assert.Equal(60, json.RootElement.GetProperty("durationSeconds").GetDouble());
        Assert.Equal(106.6980365, json.RootElement.GetProperty("geometry").GetProperty("coordinates")[0][0].GetDouble());
        Assert.False(json.RootElement.GetProperty("serviceAreaChecks")[1].GetProperty("isInServiceArea").GetBoolean());
        Assert.Equal(10.9071092, factory.Providers.LastCoordinates![1].Latitude);
        using var area = await Post(client, "service-area/validate", "{\"latitude\":10.9071092,\"longitude\":106.7700918}");
        Assert.Equal(HttpStatusCode.OK, area.StatusCode);
    }

    [Fact]
    public async Task MissingRealBoundary_Returns503ButRoutingStillWorksWithUnknownArea()
    {
        using var factory = new GeoFactory(replaceArea: false);
        using var client = AdminClient(factory);
        using var area = await Post(client, "service-area/validate", "{\"latitude\":10.7725301,\"longitude\":106.6980365}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, area.StatusCode);
        using var route = await Post(client, "routes", Points);
        Assert.Equal(HttpStatusCode.OK, route.StatusCode);
        using var json = JsonDocument.Parse(await route.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("serviceAreaChecks")[0].GetProperty("isInServiceArea").ValueKind);
        Assert.NotNull(json.RootElement.GetProperty("serviceAreaChecks")[0].GetProperty("warning").GetString());
    }

    [Theory]
    [InlineData(GeoFailure.NoRoute, 422)]
    [InlineData(GeoFailure.Timeout, 504)]
    [InlineData(GeoFailure.Connection, 502)]
    [InlineData(GeoFailure.Http, 502)]
    [InlineData(GeoFailure.InvalidResponse, 502)]
    public async Task ProviderFailures_UseSafeProblemDetails(GeoFailure failure, int status)
    {
        using var factory = new GeoFactory();
        factory.Providers.Failure = failure;
        using var client = AdminClient(factory);
        using var response = await Post(client, "routes", Points);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.Equal(failure.ToString(), json.RootElement.GetProperty("code").GetString());
        Assert.True(json.RootElement.TryGetProperty("traceId", out _));
        Assert.DoesNotContain("StackTrace", body);
        Assert.DoesNotContain(TestKey, body);
    }

    private static HttpClient AdminClient(GeoFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));
        return client;
    }

    private static Task<HttpResponseMessage> Post(HttpClient client, string endpoint, string body) =>
        client.PostAsync("/api/geo/" + endpoint, new StringContent(body, Encoding.UTF8, "application/json"));

    // Re-sign deliberately malformed variants so validation reaches the intended check.
    internal static string RewriteToken(string token, Func<IEnumerable<Claim>, IEnumerable<Claim>> rewrite,
        string signingKey = TestKey, DateTime? expires = null)
    {
        var source = new JwtSecurityTokenHandler().ReadJwtToken(token);
        var claims = source.Claims.Where(claim => claim.Type is not ("iss" or "aud" or "nbf" or "exp"));
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: source.Issuer, audience: source.Audiences.Single(), claims: rewrite(claims),
            expires: expires ?? DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)), SecurityAlgorithms.HmacSha256)));
    }

    [Theory]
    [InlineData(10.7725301, 106.6980365, true)]
    [InlineData(10.9071092, 106.7700918, false)]
    public async Task RealBoundaryAndLoadedApiConfiguration_ReturnTrueOrFalse(double latitude, double longitude, bool expected)
    {
        using var factory = new GeoFactory(replaceArea: false, realBoundary: true);
        using var client = AdminClient(factory);
        var options = factory.Services.GetRequiredService<IOptions<ServiceAreaOptions>>().Value;
        using var metadata = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "data/geospatial/boundary-source.json")));
        Assert.Equal(metadata.RootElement.GetProperty("derivedDatasetVersion").GetString(), options.Version);
        Assert.Equal(metadata.RootElement.GetProperty("derivedSha256").GetString(), options.Sha256);
        Assert.Equal(metadata.RootElement.GetProperty("sourceLicense").GetString(), options.License);
        Assert.Equal(metadata.RootElement.GetProperty("attribution").GetString() + " " + metadata.RootElement.GetProperty("sourceUrl").GetString(), options.Source);
        Assert.Equal("data/geospatial/hcm-pre-merger-ocha2020.geojson", options.BoundaryPath);
        using var response = await client.PostAsJsonAsync("/api/geo/service-area/validate", new { latitude, longitude });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(expected, json.RootElement.GetProperty("isInServiceArea").GetBoolean());
        Assert.Equal(options.Version, json.RootElement.GetProperty("boundaryVersion").GetString());
    }

    [Fact]
    public async Task RealBoundary_OutsideDestinationStillRoutesAndWarns()
    {
        using var factory = new GeoFactory(replaceArea: false, realBoundary: true);
        using var client = AdminClient(factory);
        using var response = await Post(client, "routes", Points);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var checks = json.RootElement.GetProperty("serviceAreaChecks");
        Assert.True(checks[0].GetProperty("isInServiceArea").GetBoolean());
        Assert.False(checks[1].GetProperty("isInServiceArea").GetBoolean());
        Assert.Equal(JsonValueKind.Null, checks[0].GetProperty("warning").ValueKind);
        Assert.NotEmpty(checks[1].GetProperty("warning").GetString()!);
        Assert.Equal(1, factory.Providers.Calls);
        Assert.Equal(10.9071092, factory.Providers.LastCoordinates![1].Latitude);
    }

    internal sealed class GeoFactory(bool replaceArea = true, bool realBoundary = false, bool usePhoton = false,
        Action<IServiceCollection>? configureExtra = null) : WebApplicationFactory<Program>
    {
        // Supply the same test-only settings before minimal hosting and after Sources.Clear().
        private static readonly Dictionary<string, string?> TestConfiguration = new()
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=unused.invalid;Database=unused;Username=unused",
            ["Jwt:Issuer"] = "geo-tests", ["Jwt:Audience"] = "geo-tests", ["Jwt:SigningKey"] = TestKey,
            ["Jwt:AccessTokenMinutes"] = "15", ["Jwt:PasswordChangeTokenMinutes"] = "10",
            ["Jwt:RefreshTokenDays"] = "7", ["Jwt:MaxFailedLoginAttempts"] = "5", ["Jwt:LockoutMinutes"] = "15",
            ["Smtp:Host"] = "smtp.example.invalid",
            ["Smtp:Port"] = "587",
            ["Smtp:Username"] = "geo-tests-only",
            ["Smtp:Password"] = "geo-tests-only-placeholder",
            ["Smtp:FromName"] = "Geo API tests",
            ["Smtp:FromEmail"] = "geo-tests@example.invalid",
            ["QuotationDelivery:Enabled"] = "false",
            ["CustomerEmailVerification:TokenLifetimeHours"] = "24",
            ["CustomerEmailVerification:VerificationUrl"] = "https://verification.example.invalid/customer/verify-email"
        };
        private readonly string _databaseName = "geo-tests-" + Guid.NewGuid().ToString("N");
        public Account Admin { get; } = TestAccount(1, AccountRole.Admin);
        public Account Driver { get; } = TestAccount(2, AccountRole.Driver);
        public Account TemporaryDriver { get; } = TestAccount(3, AccountRole.Driver, mustChangePassword: true);
        public Account ExpiredTemporaryDriver { get; } = TestAccount(4, AccountRole.Driver, mustChangePassword: true, expired: true);
        public FakeProviders Providers { get; } = new();
        public PhotonHandler Photon { get; } = new();

        private static Account TestAccount(long id, AccountRole role, bool mustChangePassword = false, bool expired = false) => new()
        {
            Id = id, Username = "geo-test-" + id, PasswordHash = new string('h', 60) + id,
            Role = role, Status = AccountStatus.Active, MustChangePassword = mustChangePassword,
            TemporaryPasswordExpiresAt = mustChangePassword ? DateTimeOffset.UtcNow.AddHours(expired ? -1 : 1) : null,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };

        public string Token(Account account, bool passwordChangeOnly = false) =>
            Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(account, passwordChangeOnly).Token;
        protected override IHost CreateHost(IHostBuilder builder)
        {
            // Minimal hosting reads these settings before ConfigureWebHost callbacks run.
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(TestConfiguration));
            var host = base.CreateHost(builder);
            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            db.Database.EnsureCreated();
            db.Accounts.AddRange(Admin, Driver, TemporaryDriver, ExpiredTemporaryDriver);
            db.SaveChanges();
            return host;
        }
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            if (realBoundary) builder.UseContentRoot(AppContext.BaseDirectory);
            builder.ConfigureLogging(logging => logging.ClearProviders().AddConsole());
            builder.ConfigureAppConfiguration((_, config) =>
            {
                if (!realBoundary) config.Sources.Clear();
                config.AddInMemoryCollection(TestConfiguration);
            });
            builder.ConfigureTestServices(services =>
            {
                services.Configure<Logistics.Application.Trips.CompanyHandoverOptions>(o=>{
                    o.Latitude=10.9m;o.Longitude=106.7m;o.VerificationSource="synthetic depot fixture only";
                });
                services.RemoveAll<IEmailSender>();
                services.AddSingleton<IEmailSender, FakeEmailSender>();
                // Remove the Npgsql options callback as well as the context/options registrations.
                services.RemoveAll<LogisticsDbContext>();
                services.RemoveAll<DbContextOptions<LogisticsDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<LogisticsDbContext>>();
                services.AddDbContext<LogisticsDbContext>(options => options.UseInMemoryDatabase(_databaseName)
                    .ReplaceService<IModelCustomizer, InMemoryModelCustomizer>());
                // These unrelated workers execute PostgreSQL-specific SQL; JWT validation stays real.
                foreach (var worker in services.Where(service => service.ServiceType == typeof(IHostedService)
                    && (service.ImplementationType?.Name == "TemporaryPasswordExpiryWorker"
                        || service.ImplementationType == typeof(Logistics.Api.Realtime.GpsRealtimeOutboxWorker)
                        || service.ImplementationType?.Name == "GpsRetentionWorker"
                        || service.ImplementationType == typeof(Logistics.Api.Realtime.DirectAssignmentOutboxWorker)
                          || service.ImplementationType == typeof(Logistics.Api.Quotations.QuotationOutboxWorker)
                          || service.ImplementationType == typeof(Logistics.Api.Quotations.ContractEmailWorker))).ToArray())
                    services.Remove(worker);
                services.RemoveAll<IReverseGeocodingService>();
                if (usePhoton) services.AddHttpClient<IReverseGeocodingService, PhotonGeocodingService>()
                    .ConfigurePrimaryHttpMessageHandler(() => Photon).RemoveAllLoggers();
                else services.AddSingleton<IReverseGeocodingService>(Providers);
                if (usePhoton) services.AddHttpClient<IGeocodingService, PhotonGeocodingService>()
                    .ConfigurePrimaryHttpMessageHandler(() => Photon).RemoveAllLoggers();
                else { services.RemoveAll<IGeocodingService>(); services.AddSingleton<IGeocodingService>(Providers); }
                services.RemoveAll<IRoutingService>();
                services.AddSingleton<IRoutingService>(Providers);
                services.RemoveAll<IRouteCostMatrixService>();
                services.AddSingleton<IRouteCostMatrixService>(Providers);
                if (replaceArea)
                {
                    services.RemoveAll<IServiceAreaValidator>();
                    services.AddSingleton<IServiceAreaValidator>(Providers);
                }
                configureExtra?.Invoke(services);
            });
        }
    }

    private sealed class FakeEmailSender : IEmailSender
    {
        public Task SendAsync(string recipientEmail, string subject, string htmlBody,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    // Preserve production mappings; only adapt PostgreSQL's native JSON values for InMemory.
    private sealed class InMemoryModelCustomizer(ModelCustomizerDependencies dependencies) : ModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            var converter = new ValueConverter<JsonDocument, string>(
                document => document.RootElement.GetRawText(),
                json => JsonDocument.Parse(json, default(JsonDocumentOptions)));
            foreach (var entity in modelBuilder.Model.GetEntityTypes())
                foreach (var property in entity.GetProperties().Where(property => property.ClrType == typeof(JsonDocument)))
                    property.SetValueConverter(converter);
        }
    }

    internal sealed class PhotonHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"features\":[]}") });
        }
    }

    // Fake classifications test API behavior only; they do not verify the actual HCM boundary.
    internal sealed class FakeProviders : IGeocodingService, IRoutingService, IServiceAreaValidator, IRouteCostMatrixService, IReverseGeocodingService
    {
        public Task<IReadOnlyList<GeocodingResult>> ReverseAsync(GeoCoordinate coordinate,CancellationToken token)
        {
            Calls++; if (Failure.HasValue) throw new GeoProviderException(Failure.Value);
            return Task.FromResult<IReadOnlyList<GeocodingResult>>([new("Gợi ý fixture",coordinate,null,null)]);
        }
        public int Calls { get; private set; }
        public int AreaCalls { get; private set; }
        public int MatrixCalls { get; private set; }
        public GeoFailure? Failure { get; set; }
        public IReadOnlyList<GeoCoordinate>? LastCoordinates { get; private set; }
        public Task<IReadOnlyList<GeocodingResult>> GeocodeAsync(string address, CancellationToken token)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<GeocodingResult>>([new(address, new(10.7725301, 106.6980365), null, null)]);
        }
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> coordinates, CancellationToken token)
        {
            Calls++;
            LastCoordinates = coordinates;
            if (Failure.HasValue) throw new GeoProviderException(Failure.Value);
            return Task.FromResult(new RouteCalculationResult(1000, 60, coordinates)
            { Legs = Enumerable.Range(0, coordinates.Count - 1).Select(_ => new RouteLegResult(1000.0 / (coordinates.Count - 1), 60.0 / (coordinates.Count - 1))).ToArray() });
        }
        public ServiceAreaResult Validate(GeoCoordinate coordinate)
        {
            AreaCalls++;
            return new(coordinate, coordinate.Latitude < 10.9,
                coordinate.Latitude < 10.9 ? null : "synthetic outside warning", "fake-test-only");
        }
        public Task<RouteCostMatrix> GetAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken token)
        {
            MatrixCalls++;
            if (Failure.HasValue) throw new GeoProviderException(Failure.Value);
            var n = points.Count;
            return Task.FromResult(new RouteCostMatrix(Enumerable.Range(0, n).Select(i => Enumerable.Range(0, n).Select(j => (double?)Math.Abs(i - j)).ToArray()).ToArray(),
                Enumerable.Range(0, n).Select(i => Enumerable.Range(0, n).Select(j => (double?)Math.Abs(i - j) * 10).ToArray()).ToArray()));
        }
    }
}
