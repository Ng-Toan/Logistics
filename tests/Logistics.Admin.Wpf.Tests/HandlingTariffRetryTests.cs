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
public sealed class HandlingTariffRetryTests
{
    private sealed class LostResponse:HttpMessageHandler
    {
        public List<HandlingTariffInput> Writes {get;}=[];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Writes.Add((await request.Content!.ReadFromJsonAsync<HandlingTariffInput>(cancellationToken:ct))!);
            if(Writes.Count==1)throw new HttpRequestException("Synthetic lost response");
            return new(HttpStatusCode.BadRequest){Content=JsonContent.Create(new{detail="Synthetic definite rejection"})};
        }
    }
    [Fact] public void HandlingEditorShowsTheCurrentSharedTableAndKeepsOperationOnUnknownOutcome()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var session=new AuthenticationSession();session.Set(new(1,"fixture","Admin","synthetic-access-token",DateTimeOffset.UtcNow.AddHours(1),null,null,false));
        var handler=new LostResponse();using var http=new HttpClient(handler){BaseAddress=new("https://fixture.invalid/")};
        var window=new HandlingTariffWindow(new(http,session),[new(1,DateTimeOffset.Parse("2020-01-01T00:00:00+07:00"),[new(500,150000),new(1000,250000)])]);
        try
        {
            var grid=(DataGrid)typeof(HandlingTariffWindow).GetField("_grid",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!;
            var save=(Button)typeof(HandlingTariffWindow).GetField("_save",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!;
            var root=(FrameworkElement)window.Content;root.Measure(new(610,570));root.Arrange(new Rect(0,0,610,570));root.UpdateLayout();
            Assert.True(grid.ActualHeight>=200);Assert.Equal(2,grid.Items.OfType<HandlingTariffWindow.BandRow>().Count());
            async Task Click(){save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));var until=DateTime.UtcNow.AddSeconds(5);while(!save.IsEnabled&&DateTime.UtcNow<until)await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);Assert.True(save.IsEnabled);}
            await Click();Assert.Single(handler.Writes);var row=grid.Items.OfType<HandlingTariffWindow.BandRow>().First();row.PriceVnd="160000";
            await Click();Assert.Single(handler.Writes);row.PriceVnd="150000";await Click();Assert.Equal(2,handler.Writes.Count);
            Assert.NotEqual(Guid.Empty,handler.Writes[0].OperationId);Assert.Equal(handler.Writes[0].OperationId,handler.Writes[1].OperationId);Assert.Equal(handler.Writes[0].Bands,handler.Writes[1].Bands);
        }
        finally{window.Close();}
    });
}
