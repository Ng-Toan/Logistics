using System.Net;
using System.Net.Http.Headers;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Dashboard;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.Reports;

public sealed class ReportsExportApiTests
{
    [Theory]
    [InlineData("anonymous", 401)]
    [InlineData("driver", 403)]
    [InlineData("staff", 403)]
    public async Task Export_RequiresAdminAccessSession(string role, int expected)
    {
        using var factory = DashboardReadServiceTests.Factory();
        using var client = factory.CreateClient();

        if (role == "driver")
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", factory.Token(factory.Driver));
        }
        else if (role == "staff")
        {
            var staff = new Account
            {
                Id = 26,
                Username = "staff-reports-export",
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

        using var response = await client.GetAsync("/api/reports/export?fromDate=2026-12-01&toDate=2026-12-31&format=XLSX");
        Assert.Equal(expected, (int)response.StatusCode);
    }

    [Theory]
    [InlineData("XLSX", "logistics-report-20261201-20261231.xlsx")]
    [InlineData("CSV", "logistics-report-20261201-20261231.csv")]
    [InlineData("PDF", "logistics-report-20261201-20261231.pdf")]
    public async Task Export_ReturnsDownloadableFileWithNoStoreAndContentLength(string format, string expectedFileName)
    {
        if (format == "PDF" && !OperatingSystem.IsWindows())
        {
            return;
        }

        using var factory = DashboardReadServiceTests.Factory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));

        using var response = await client.GetAsync(
            $"/api/reports/export?fromDate=2026-12-01&toDate=2026-12-31&format={format}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(expectedFileName, response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length > 0);
        Assert.Equal(bytes.Length, response.Content.Headers.ContentLength);
    }

    [Fact]
    public async Task Export_RejectsUnknownFormatWith400()
    {
        using var factory = DashboardReadServiceTests.Factory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));

        using var response = await client.GetAsync(
            "/api/reports/export?fromDate=2026-12-01&toDate=2026-12-31&format=DOCX");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
