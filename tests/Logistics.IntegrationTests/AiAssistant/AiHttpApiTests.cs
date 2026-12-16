using Logistics.Application.AiAssistant;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Contracts.AiAssistant;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Json;
using System.Net;
using System.Text.Json.Nodes;
using System.Text;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class AiAuthorizationTests
{
    [Fact]
    public async Task RealApiAuthenticationRejectsAnonymousDriverStaffAndLockedAdmin()
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        var staff = new Account { Id = 100, Username = "ai-staff-fixture", PasswordHash = new string('x', 60),
            Role = AccountRole.Staff, Status = AccountStatus.Active, MustChangePassword = false };
        using (var scope = factory.Services.CreateScope())
        { var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>(); db.Accounts.Add(staff); db.SaveChanges(); }
        var urls = new[] { "api/ai-assistant/capability", "api/ai-assistant/conversations", "api/ai-assistant/conversations/" + Guid.NewGuid() };
        foreach (var url in urls)
        {
            client.DefaultRequestHeaders.Authorization = null;
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(url)).StatusCode);
            client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Driver));
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(url)).StatusCode);
            client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(staff));
            Assert.Contains((await client.GetAsync(url)).StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        }
        var token = factory.Token(factory.Admin);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            var admin = await db.Accounts.FindAsync(factory.Admin.Id); admin!.Status = AccountStatus.Locked; await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(urls[0])).StatusCode);
    }
    [Fact]
    public async Task DefaultDisabledCapabilityStillAllowsManualApiStartup()
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        var capability = await client.GetFromJsonAsync<Logistics.Contracts.AiAssistant.AiCapability>("api/ai-assistant/capability");
        Assert.False(capability!.Enabled);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("api/auth/me")).StatusCode);
    }
}

public sealed class AiChatMvcTests
{
    private sealed class Probe { public int ServiceCalls; public int ModelCalls; public Guid Owned = Guid.NewGuid(); }
    private static GeoApiTests.GeoFactory Factory(Probe probe) => new(configureExtra: services =>
    {
        services.AddSingleton<Microsoft.Extensions.Options.IOptions<StaffWorkflowOptions>>(
            Microsoft.Extensions.Options.Options.Create(new StaffWorkflowOptions { Enabled = true }));
        services.RemoveAll<IAiAssistantService>();
        services.AddScoped<IAiAssistantService>(p => new MvcAssistant(p.GetRequiredService<IStaffWorkflowActor>(), probe));
    });
    [Fact]
    public async Task ValidMessageTraversesJwtMvcRecordBindingServiceAndFakeModelWithout500()
    {
        var probe = new Probe(); using var factory = Factory(probe); using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        var response = await client.PostAsJsonAsync($"api/ai-assistant/conversations/{probe.Owned}/messages", new AiChatInput(Guid.NewGuid(), 1, "Tôi cần gửi 500 kg hàng"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AiConversationResponse>();
        Assert.Equal("Tôi cần gửi 500 kg hàng", Assert.Single(body!.Turns).UserText);
        Assert.Equal("Bạn vui lòng cho biết khách hàng và điểm lấy/giao.", body.Turns[0].Answer);
        Assert.Equal(1, probe.ServiceCalls); Assert.Equal(1, probe.ModelCalls);
    }
    [Theory]
    [InlineData("missing")][InlineData("null")][InlineData("empty")][InlineData("whitespace")][InlineData("long")]
    public async Task InvalidMessageReturns400BeforeServiceOrModel(string kind)
    {
        var probe = new Probe(); using var factory = Factory(probe); using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        var json = new JsonObject { ["clientMessageId"] = Guid.NewGuid(), ["version"] = 1 };
        if (kind != "missing") json["text"] = kind switch { "null" => null, "empty" => "", "whitespace" => "  \t\r\n", _ => new string('x', 8001) };
        using var response = await client.PostAsync($"api/ai-assistant/conversations/{probe.Owned}/messages", new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, probe.ServiceCalls); Assert.Equal(0, probe.ModelCalls);
    }
    [Fact]
    public async Task PostRejectsAnonymousStaffDriverAndOtherOwnerThroughRealPolicies()
    {
        var probe = new Probe(); using var factory = Factory(probe); using var client = factory.CreateClient();
        var input = new AiChatInput(Guid.NewGuid(), 1, "Kiểm tra yêu cầu");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync($"api/ai-assistant/conversations/{probe.Owned}/messages", input)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync($"api/ai-assistant/conversations/{probe.Owned}/cards/{Guid.NewGuid()}/actions", new AiCardAction(Guid.NewGuid(),"Defer"))).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Driver));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"api/ai-assistant/conversations/{probe.Owned}/messages", input)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"api/ai-assistant/conversations/{probe.Owned}/cards/{Guid.NewGuid()}/actions", new AiCardAction(Guid.NewGuid(),"Defer"))).StatusCode);
        var staff = new Account { Id = 900, Username = "mvc-ai-staff", PasswordHash = new string('x', 60), Role = AccountRole.Staff, Status = AccountStatus.Active, MustChangePassword = false };
        using (var scope = factory.Services.CreateScope())
        { var db = scope.ServiceProvider.GetRequiredService<Logistics.Infrastructure.Persistence.LogisticsDbContext>(); db.Add(staff); await db.SaveChangesAsync(); }
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(staff));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"api/ai-assistant/conversations/{probe.Owned}/messages", input)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"api/ai-assistant/conversations/{Guid.NewGuid()}/messages", input)).StatusCode);
        Assert.Equal(0, probe.ModelCalls);
    }
    // The narrow MVC probe runs on every CI host, including when PostgreSQL opt-in is absent.
    // The additional HTTP/PostgreSQL case below resolves the actual assistant service.
    private sealed class MvcAssistant(IStaffWorkflowActor actor, Probe probe) : IAiAssistantService
    {
        public async Task<AiConversationResponse> ChatAsync(Guid id, AiChatInput input, CancellationToken ct)
        {
            probe.ServiceCalls++;
            if (actor.Role != AccountRole.Admin || actor.AccountId != 1) throw new ForbiddenException("Admin only");
            if (id != probe.Owned) throw new NotFoundException("Not owned");
            if (string.IsNullOrWhiteSpace(input.Text) || input.Text.Length > 8000) throw new BadRequestException("Invalid message");
            var model = new McpProtocolTests.ScriptModel((_, _) => { probe.ModelCalls++; return JsonNode.Parse("""{"role":"model","parts":[{"text":"Bạn vui lòng cho biết khách hàng và điểm lấy/giao."}]}""")!.AsObject(); });
            var answer = await model.GenerateAsync("fixture", new(), [], ct);
            return new(id, null, null, "Fixture", 2, false, [new(Guid.NewGuid(), input.ClientMessageId, 1, input.Text,
                answer.Content["parts"]![0]!["text"]!.GetValue<string>(), "Completed", null, DateTimeOffset.UtcNow)], null);
        }
        public Task<AiCapability> CapabilityAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<AiConversationSummary>> ListAsync(long? requestId, CancellationToken ct) => throw new NotSupportedException();
        public Task<AiConversationHistoryPage> HistoryAsync(int offset, CancellationToken ct) => throw new NotSupportedException();
        public Task<AiConversationResponse> StartAsync(StartAiConversation input, CancellationToken ct) => throw new NotSupportedException();
        public Task<AiConversationResponse> GetAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<AiConversationResponse> EditAsync(Guid id, AiEditProposal input, CancellationToken ct) => throw new NotSupportedException();
        public Task<AiDraftResult> ConfirmAsync(Guid id, AiConfirmDraft input, CancellationToken ct) => throw new NotSupportedException();
        public Task<AiConversationResponse> ActOnCardAsync(Guid id, Guid cardId, AiCardAction input, CancellationToken ct) => throw new NotSupportedException();
    }
}

public sealed class AiChatHttpPostgreSqlTests(AiPostgreSqlFixture fixture) : IClassFixture<AiPostgreSqlFixture>
{
    [Log36PostgreSqlFact]
    public async Task HttpMessageRunsActualAssistantPersistenceAndFakeModel()
    {
        var model = new McpProtocolTests.ScriptModel((_, _) => JsonNode.Parse("""{"role":"model","parts":[{"text":"Cần thêm dữ liệu khách hàng và điểm giao nhận."}]}""")!.AsObject());
        using var factory = new GeoApiTests.GeoFactory(configureExtra: services =>
        {
            services.RemoveAll<IAiAssistantService>();
            services.AddScoped<ScopeDb>(_ => new(fixture.Db()));
            services.AddScoped<IAiAssistantService>(p => fixture.HttpService(p.GetRequiredService<ScopeDb>().Db, model, p.GetRequiredService<IStaffWorkflowActor>()));
        });
        using var client = factory.CreateClient(); Assert.Equal(factory.Admin.Id, fixture.AdminId);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        var start = await client.PostAsJsonAsync("api/ai-assistant/conversations", new StartAiConversation());
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var c = (await start.Content.ReadFromJsonAsync<AiConversationResponse>())!;
        var post = await client.PostAsJsonAsync($"api/ai-assistant/conversations/{c.Id}/messages", new AiChatInput(Guid.NewGuid(), c.Version, "Soạn yêu cầu mới"));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var result = (await post.Content.ReadFromJsonAsync<AiConversationResponse>())!;
        Assert.Equal("Completed", Assert.Single(result.Turns).Status); Assert.Equal(1, model.Calls);
        var history = await client.GetFromJsonAsync<AiConversationHistoryPage>("api/ai-assistant/history?offset=0");
        Assert.InRange(history!.Items.Count, 1, 50);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("api/ai-assistant/history?offset=-1")).StatusCode);
        var restored = await client.GetFromJsonAsync<AiConversationResponse>($"api/ai-assistant/conversations/{c.Id}");
        Assert.Equal(result.Turns[0].Answer, restored!.Turns[0].Answer);
        await using var foreignDb = fixture.Db();
        var foreignOwner = new Account { Username = "http-owner-" + Guid.NewGuid().ToString("N")[..10], PasswordHash = new string('x', 60),
            Role = AccountRole.Driver, Status = AccountStatus.Active, MustChangePassword = false, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        foreignDb.Add(foreignOwner); await foreignDb.SaveChangesAsync();
        var foreign = new Logistics.Domain.Entities.AiConversation { Id = Guid.NewGuid(), AdminId = foreignOwner.Id, Title = "Other owner fixture", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        foreignDb.Add(foreign); await foreignDb.SaveChangesAsync();
        var denied = await client.PostAsJsonAsync($"api/ai-assistant/conversations/{foreign.Id}/messages", new AiChatInput(Guid.NewGuid(), 1, "Không được đọc hội thoại khác"));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode); Assert.Equal(1, model.Calls);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"api/ai-assistant/conversations/{foreign.Id}/cards/{Guid.NewGuid()}/actions", new AiCardAction(Guid.NewGuid(),"Defer"))).StatusCode);
    }
    private sealed class ScopeDb(Logistics.Infrastructure.Persistence.LogisticsDbContext db) : IDisposable
    { public Logistics.Infrastructure.Persistence.LogisticsDbContext Db { get; } = db; public void Dispose() => Db.Dispose(); }
}
