using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Pricing;
using Logistics.Contracts.Quotations;

namespace Logistics.Admin.Wpf.Tests;

public sealed class RouteTariffRetryTests
{
    private sealed class LostResponse : HttpMessageHandler
    {
        public List<RouteTariffInput> Writes { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Writes.Add((await request.Content!.ReadFromJsonAsync<RouteTariffInput>(cancellationToken:ct))!);
            if (Writes.Count == 1) throw new HttpRequestException("Synthetic lost response after possible commit");
            return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { detail = "Synthetic definite rejection" }) };
        }
    }
    [Fact]
    public void UnknownOutcomeKeepsTheOperationAndPayloadForRetryAndRejectsAnAccidentalEdit() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var session = new AuthenticationSession(); session.Set(new(1,"fixture","Admin","synthetic-access-token",DateTimeOffset.UtcNow.AddHours(1),null,null,false));
        var handler = new LostResponse(); using var http = new HttpClient(handler) { BaseAddress = new("https://fixture.invalid/") };
        var window = new RouteTariffWindow(new(http, session), [new(1,"Fixture van",900)], [], null);
        try
        {
            var bands = (DataGrid)window.FindName("BandsGrid");
            foreach (var item in bands.Items) item.GetType().GetProperty("Fare")!.SetValue(item,"100000");
            var fee=(TextBox)window.FindName("StopFee");fee.Text="30000";
            var save=(Button)window.FindName("SaveButton");
            async Task Click()
            {
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var until=DateTime.UtcNow.AddSeconds(5);
                while(!save.IsEnabled&&DateTime.UtcNow<until) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(save.IsEnabled);
            }
            await Click(); Assert.Single(handler.Writes); Assert.NotEqual(Guid.Empty,handler.Writes[0].OperationId);
            fee.Text="31000"; await Click(); Assert.Single(handler.Writes);
            fee.Text="30000"; await Click(); Assert.Equal(2,handler.Writes.Count);
            Assert.Equal(handler.Writes[0].OperationId,handler.Writes[1].OperationId);
            Assert.Equal(handler.Writes[0].EffectiveFrom,handler.Writes[1].EffectiveFrom);
            Assert.Equal(handler.Writes[0].Bands,handler.Writes[1].Bands);
            fee.Text="31000";await Click();Assert.Equal(3,handler.Writes.Count);
            Assert.NotEqual(handler.Writes[1].OperationId,handler.Writes[2].OperationId);
        }
        finally { window.Close(); }
    });
}
