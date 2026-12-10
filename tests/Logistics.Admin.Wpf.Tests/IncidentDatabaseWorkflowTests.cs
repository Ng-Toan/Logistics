using System.Net.Http.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Incidents;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Incidents;
using Logistics.Contracts.Trips;
using Logistics.IntegrationTests.Trips;
using Npgsql;

namespace Logistics.Admin.Wpf.Tests;

public sealed class IncidentDatabaseWorkflowTests
{
    [Log35WpfFact]
    public async Task AdminWpfAcceptsAndResolvesRealDriverReportInPostgres()
    {
        await TripExecutionPostgreSqlTests.WithIncidentForWpfAsync(async (factory, adminId, driverClient, initial) =>
        {
            using var adminClient = factory.CreateClient();
            var adminToken = await factory.TokenAsync(adminId);
            TripPlanningWorkflowTests.Sta(async () =>
            {
                var view = new IncidentView(new IncidentApiClient(adminClient, new Session(adminToken)), new TripClient());
                var window = new Window { Content = view, Width = 1100, Height = 700 };
                window.Show();
                try
                {
                    var grid = (DataGrid)view.FindName("IncidentGrid");
                    for (var attempt = 0; attempt < 100 && grid.Items.Count == 0; attempt++) await Task.Delay(100);
                    Assert.Single(grid.Items);
                    grid.SelectedIndex = 0;
                    var accept = (Button)view.FindName("AcceptButton");
                    Assert.True(accept.IsEnabled);
                    accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    for (var attempt = 0; attempt < 100; attempt++)
                    {
                        var reports = await driverClient.GetFromJsonAsync<List<IncidentResponse>>("/driver-data/incidents");
                        if (reports?.Single().Status == "InProgress") break;
                        await Task.Delay(100);
                    }
                    var visible = Assert.Single((await driverClient.GetFromJsonAsync<List<IncidentResponse>>("/driver-data/incidents"))!);
                    Assert.Equal("InProgress", visible.Status);
                    await using var connection = await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
                    await using var command = new NpgsqlCommand("SELECT status FROM incidents WHERE incident_id=@id", connection);
                    command.Parameters.AddWithValue("id", initial.Id);
                    Assert.Equal("IN_PROGRESS", await command.ExecuteScalarAsync());
                    var resolve = (Button)view.FindName("ResolveButton");
                    for (var attempt = 0; attempt < 100 && !resolve.IsEnabled; attempt++)
                    {
                        grid.SelectedIndex = 0;
                        await Task.Delay(50);
                    }
                    Assert.True(resolve.IsEnabled);
                    _ = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        var dialog = window.OwnedWindows.OfType<IncidentTextWindow>().Single();
                        var content = (StackPanel)dialog.Content;
                        content.Children.OfType<TextBox>().Single().Text = "Đã sửa xe và tiếp tục chuyến";
                        content.Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }));
                    resolve.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    for (var attempt = 0; attempt < 100; attempt++)
                    {
                        var reports = await driverClient.GetFromJsonAsync<List<IncidentResponse>>("/driver-data/incidents");
                        if (reports?.Single().Status == "Resolved") break;
                        await Task.Delay(100);
                    }
                    visible = Assert.Single((await driverClient.GetFromJsonAsync<List<IncidentResponse>>("/driver-data/incidents"))!);
                    Assert.Equal("Resolved", visible.Status);
                    Assert.Equal("Đã sửa xe và tiếp tục chuyến", visible.Resolution);
                    Assert.Equal("RESOLVED", await command.ExecuteScalarAsync());
                }
                finally { window.Close(); }
            });
        });
    }

    private sealed class Session(string token) : IAuthenticationSession
    {
        public long? AccountId => null;
        public string? Username => "test-admin";
        public string? Role => "Admin";
        public string? AccessToken => token;
        public DateTimeOffset? AccessTokenExpiresAt => null;
        public string? RefreshToken => null;
        public DateTimeOffset? RefreshTokenExpiresAt => null;
        public bool IsAuthenticated => true;
        public void Set(LoginResponse response) => throw new NotSupportedException();
        public void Update(CurrentUserResponse user) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
    }

    private sealed class TripClient : ITripApiClient
    {
        public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token = default) => throw new NotSupportedException();
        public Task<TripCreatePreviewResponse> PreviewAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token = default) => throw new NotSupportedException();
        public Task<TripDetailResponse> GetAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
        public Task<TripDetailResponse> CreateAsync(CreateTripRequest input, CancellationToken token = default) => throw new NotSupportedException();
        public Task<TripDetailResponse> UpdateTimeAsync(long id, UpdateTripTimeRequest input, CancellationToken token = default) => throw new NotSupportedException();
    }
}

internal sealed class Log35WpfFactAttribute : FactAttribute
{
    public Log35WpfFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("LOGISTICS_LOG31_DISPOSABLE") != "1"
            || Environment.GetEnvironmentVariable("LOGISTICS_LOG35_WPF_DISPOSABLE") != "1")
            Skip = "Requires the dedicated PostgreSQL fixture and explicit LOG-35 WPF opt-in; run separately from other database tests.";
    }
}
