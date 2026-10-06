using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Logistics.Application.Geospatial;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Geospatial;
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
    public async Task SuggestionEndpointReturnsConfirmedPlansAndIdChecksWithoutDatabase()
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
    [InlineData("routes")]
    [InlineData("routes/suggest")]
    [InlineData("service-area/validate")]
    public async Task EveryEndpoint_RequiresAdminAccessToken(string endpoint)
    {
        using var factory = new GeoFactory();
        using var client = factory.CreateClient();
        foreach (var (role, purpose, expected) in new[]
        {
            ("", "", HttpStatusCode.Unauthorized),
            ("Driver", "access", HttpStatusCode.Forbidden),
            ("Admin", "password_change", HttpStatusCode.Forbidden),
            ("Admin", "refresh", HttpStatusCode.Forbidden)
        })
        {
            client.DefaultRequestHeaders.Authorization = role == "" ? null : new AuthenticationHeaderValue("Bearer", Token(role, purpose));
            using var response = await Post(client, endpoint, "{}");
            Assert.Equal(expected, response.StatusCode);
        }
        Assert.Equal(0, factory.Providers.Calls);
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
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token("Admin", "access"));
        return client;
    }

    private static Task<HttpResponseMessage> Post(HttpClient client, string endpoint, string body) =>
        client.PostAsync("/api/geo/" + endpoint, new StringContent(body, Encoding.UTF8, "application/json"));

    private static string Token(string role, string purpose) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        issuer: "geo-tests", audience: "geo-tests", claims: [new Claim(ClaimTypes.Role, role), new Claim("token_purpose", purpose)],
        expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestKey)), SecurityAlgorithms.HmacSha256)));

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

    private sealed class GeoFactory(bool replaceArea = true, bool realBoundary = false, bool usePhoton = false) : WebApplicationFactory<Program>
    {
        public FakeProviders Providers { get; } = new();
        public PhotonHandler Photon { get; } = new();
        protected override IHost CreateHost(IHostBuilder builder)
        {
            // Minimal hosting reads these settings before ConfigureWebHost callbacks run.
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=unused.invalid;Database=unused;Username=unused",
                ["Jwt:Issuer"] = "geo-tests", ["Jwt:Audience"] = "geo-tests", ["Jwt:SigningKey"] = TestKey
            }));
            return base.CreateHost(builder);
        }
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            if (realBoundary) builder.UseContentRoot(AppContext.BaseDirectory);
            builder.ConfigureLogging(logging => logging.ClearProviders().AddConsole());
            builder.ConfigureAppConfiguration((_, config) =>
            {
                if (!realBoundary) config.Sources.Clear();
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = "Host=unused.invalid;Database=unused;Username=unused",
                    ["Jwt:Issuer"] = "geo-tests", ["Jwt:Audience"] = "geo-tests", ["Jwt:SigningKey"] = TestKey
                });
            });
            builder.ConfigureTestServices(services =>
            {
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
            });
        }
    }

    private sealed class PhotonHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"features\":[]}") });
        }
    }

    // Fake classifications test API behavior only; they do not verify the actual HCM boundary.
    private sealed class FakeProviders : IGeocodingService, IRoutingService, IServiceAreaValidator, IRouteCostMatrixService
    {
        public int Calls { get; private set; }
        public int AreaCalls { get; private set; }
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
            if (Failure.HasValue) throw new GeoProviderException(Failure.Value);
            var n = points.Count;
            return Task.FromResult(new RouteCostMatrix(Enumerable.Range(0, n).Select(i => Enumerable.Range(0, n).Select(j => (double?)Math.Abs(i - j)).ToArray()).ToArray(),
                Enumerable.Range(0, n).Select(i => Enumerable.Range(0, n).Select(j => (double?)Math.Abs(i - j) * 10).ToArray()).ToArray()));
        }
    }
}
