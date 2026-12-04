using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Trips;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;

namespace Logistics.Admin.Wpf.Tests;

public sealed class RedeliveryValidationRegressionTests
{
    private static RedeliveryFixtureApi Fixture()
    {
        var api=new RedeliveryFixtureApi();api.Sources=[api.Sources[0] with{Quantity=4,WeightKg=4,ReservedQuantity=0,ReservedWeightKg=0,Children=[]}];return api;
    }
    private static bool HasFieldError(TextBox field,string text)=>((StackPanel)field.Parent).Children.OfType<TextBlock>().Any(t=>t.Text.Contains(text));
    private static void Contact(RedeliveryCreateWindow window,string name="Kho fixture")
    {Field(window,"Người liên hệ tại Kho *").Text=name;Field(window,"Điện thoại tại Kho *").Text="0901234567";}
    [Theory][InlineData("4","2")][InlineData("2","4")]
    public void CreateRejectsOneSidedBalanceBeforeSendingAndKeepsInput(string q,string kg)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=Fixture();var window=new RedeliveryCreateWindow(api,api.Sources,_=>Task.CompletedTask);window.Show();
        try
        {
            All<RadioButton>(window).Single(r=>Equals(r.Content,"Một phần")).IsChecked=true;Contact(window);
            var quantity=Field(window,"Số lượng (thùng)");var weight=Field(window,"Khối lượng (kg)");quantity.Text=q;weight.Text=kg;
            Click(window,"Tạo yêu cầu giao bổ sung");await Idle();Assert.Equal(0,api.CreateCalls);Assert.Equal(q,quantity.Text);Assert.Equal(kg,weight.Text);Assert.True(HasFieldError(weight,"Số dư"));
            Click(window,"Tải lại nguồn");await Idle();Assert.Equal(q,quantity.Text);Assert.Equal(kg,weight.Text);
            quantity.Text="1";weight.Text="2";Click(window,"Tạo yêu cầu giao bổ sung");await Idle();Assert.Equal(1,api.CreateCalls);Assert.Equal(1,api.LastCreate!.Items[0].Quantity);Assert.Equal(2,api.LastCreate.Items[0].WeightKg);
        }
        finally{window.Close();}
    });
    [Fact] public void RecordRejectsInvalidResizeAndAllowsRepairOfLegacyDraft()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=Fixture();api.Sources[0]=api.Sources[0] with{ReservedQuantity=4,ReservedWeightKg=2};api.Saved=api.Saved with{Items=[new(1,2,4,2,1)]};
        var window=new RedeliveryRecordWindow(api,api.Saved,()=>Task.CompletedTask);window.Show();await Idle();
        try
        {
            Assert.Contains(All<TextBlock>(window),t=>t.Text.Contains("Cần đối chiếu"));Assert.True(Button(window,"Lưu lượng nháp").IsEnabled);
            Assert.False(Button(window,"Kiểm tra và xác nhận sẵn sàng").IsEnabled);
            Click(window,"Lưu lượng nháp");await Idle();Assert.Equal(1,api.Saved.RowVersion);Assert.Equal("4",Field(window,"Số lượng (thùng)").Text);
            Field(window,"Số lượng (thùng)").Text="2";Field(window,"Khối lượng (kg)").Text="4";Click(window,"Lưu lượng nháp");await Idle();Assert.Equal(1,api.Saved.RowVersion);
            Field(window,"Khối lượng (kg)").Text="2";Click(window,"Lưu lượng nháp");await Idle();Assert.Equal(2,api.Saved.RowVersion);Assert.Equal(2,api.Saved.Items![0].Quantity);Assert.Equal(2,api.Saved.Items[0].WeightKg);
        }
        finally{window.Close();}
    });
    [Theory][InlineData(151)][InlineData(0)]
    public void NameValidationUsesTrimAndKeepsInvalidInput(int length)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=Fixture();var window=new RedeliveryCreateWindow(api,api.Sources,_=>Task.CompletedTask);window.Show();
        try
        {
            var entered="  "+new string('N',length)+"  ";Contact(window,entered);Click(window,"Tạo yêu cầu giao bổ sung");await Idle();
            var field=Field(window,"Người liên hệ tại Kho *");Assert.Equal(0,api.CreateCalls);Assert.Equal(entered,field.Text);Assert.True(HasFieldError(field,"150"));
            field.Text="  "+new string('N',150)+"  ";Click(window,"Tạo yêu cầu giao bổ sung");await Idle();Assert.Equal(1,api.CreateCalls);Assert.Equal(new string('N',150),api.LastCreate!.PickupContactName);
        }
        finally{window.Close();}
    });
    [Fact] public void ServerFieldErrorAppearsAtWarehouseContactAndKeepsForm()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=Fixture();api.Create=()=>throw new AuthenticationApiException("Dữ liệu không hợp lệ",HttpStatusCode.BadRequest){ValidationErrors=new Dictionary<string,string[]>{{"PickupContactName",[WarehouseRedeliveryRules.ContactNameMessage]}}};
        var window=new RedeliveryCreateWindow(api,api.Sources,_=>Task.CompletedTask);window.Show();
        try
        {
            Contact(window);Click(window,"Tạo yêu cầu giao bổ sung");await Idle();Assert.Equal(1,api.CreateCalls);Assert.True(window.IsVisible);
            var field=Field(window,"Người liên hệ tại Kho *");Assert.Equal("Kho fixture",field.Text);Assert.True(HasFieldError(field,"150"));Assert.Equal("4",Field(window,"Số lượng (thùng)").Text);
            Assert.True(Button(window,"Tạo yêu cầu giao bổ sung").IsEnabled);
        }
        finally{window.Close();}
    });
    [Fact] public async Task TripClientPreservesValidationFieldsWithoutMarkingOutcomeUnknown()
    {
        using var http=new HttpClient(new ValidationHandler()){BaseAddress=new("https://fixture.invalid/")};
        var session=(IAuthenticationSession)Activator.CreateInstance(typeof(ITripApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.AuthenticationSession",true)!)!;
        session.Set(new LoginResponse(1,"admin","Admin","fixture-token",DateTimeOffset.UtcNow.AddMinutes(5),null,null,false));
        var api=(ITripApiClient)Activator.CreateInstance(typeof(ITripApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.TripApiClient",true)!,http,session)!;
        var error=await Assert.ThrowsAsync<AuthenticationApiException>(()=>api.CreateRedeliveryAsync(new(Guid.NewGuid(),11,[],PickupContactName:new string('N',151))));
        Assert.Equal(HttpStatusCode.BadRequest,error.StatusCode);Assert.False(error.OutcomeUnknown);Assert.Equal(WarehouseRedeliveryRules.ContactNameMessage,error.ValidationErrors!["PickupContactName"][0]);
    }
    private sealed class ValidationHandler:HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest){Content=JsonContent.Create(new{detail="Dữ liệu không hợp lệ",errors=new Dictionary<string,string[]>{{"PickupContactName",[WarehouseRedeliveryRules.ContactNameMessage]}}})});
    }
}
