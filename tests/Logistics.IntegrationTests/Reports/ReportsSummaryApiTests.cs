using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Contracts.Reports;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Dashboard;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.Reports;

public sealed class ReportsSummaryApiTests
{
    [Theory]
    [InlineData("anonymous", 401)]
    [InlineData("driver", 403)]
    [InlineData("staff", 403)]
    [InlineData("password-change", 403)]
    public async Task Summary_RequiresAdminAccessSession(string role, int expected)
    {
        using var factory = DashboardReadServiceTests.Factory();
        using var client = factory.CreateClient();

        if (role == "driver")
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", factory.Token(factory.Driver));
        }
        else if (role == "password-change")
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", factory.Token(factory.TemporaryDriver, true));
        }
        else if (role == "staff")
        {
            var staff = new Account
            {
                Id = 25,
                Username = "staff-reports",
                Role = AccountRole.Staff,
                MustChangePassword = false,
                PasswordHash = "fixture-only"
            };
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            db.Accounts.Add(staff);
            await db.SaveChangesAsync();
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", factory.Token(staff));
        }

        using var response = await client.GetAsync("/api/reports/summary?fromDate=2026-12-01&toDate=2026-12-31");
        Assert.Equal(expected, (int)response.StatusCode);
    }

    [Fact]
    public async Task Summary_ReturnsNoStoreAndHonestEvidenceUnavailableInMemory()
    {
        using var factory = DashboardReadServiceTests.Factory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));

        using var response = await client.GetAsync(
            "/api/reports/summary?fromDate=2026-12-01&toDate=2026-12-31&groupBy=WEEK&orderChannel=ALL");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);

        var snapshot = await response.Content.ReadFromJsonAsync<ReportSnapshot>();
        Assert.NotNull(snapshot);
        Assert.True(snapshot.IsEvidenceUnavailable);
        Assert.False(snapshot.RecognizedRevenue.IsComplete);
        Assert.Null(snapshot.RevenueLessDriverPayrollVnd);
        Assert.Equal(ReportFilterConstants.TopCustomersCohortNote, snapshot.TopCustomersCohortNote);
        Assert.Equal(8, snapshot.TripCohort.ByCurrentStatus.Count);
        Assert.Equal(4, snapshot.IncidentCohort.ByContinuationStatus.Count);
    }

    [Fact]
    public async Task Summary_RejectsInvalidDateRangeWith400()
    {
        using var factory = DashboardReadServiceTests.Factory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));

        using var outOfDomain = await client.GetAsync("/api/reports/summary?fromDate=1999-12-31&toDate=2000-01-05");
        Assert.Equal(HttpStatusCode.BadRequest, outOfDomain.StatusCode);

        using var reversed = await client.GetAsync("/api/reports/summary?fromDate=2026-12-10&toDate=2026-12-01");
        Assert.Equal(HttpStatusCode.BadRequest, reversed.StatusCode);

        using var badChannel = await client.GetAsync(
            "/api/reports/summary?fromDate=2026-12-01&toDate=2026-12-05&orderChannel=VIP");
        Assert.Equal(HttpStatusCode.BadRequest, badChannel.StatusCode);
    }
}
