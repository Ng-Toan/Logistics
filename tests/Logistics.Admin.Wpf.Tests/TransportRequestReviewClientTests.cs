using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class TransportRequestApiClientTests
{
    [Theory][InlineData("approve")][InlineData("reject")][InlineData("delete")]
    public async Task ReviewRoutesCaptureVersionAndForbidReplay(string action)
    {
        var handler=new Handler(async request=>
        {
            Assert.True(request.Options.TryGetValue(new HttpRequestOptionsKey<bool>("Logistics.Auth.NoReplay"),out var noReplay)&&noReplay);
            Assert.Equal(action=="delete"?HttpMethod.Delete:HttpMethod.Post,request.Method);
            Assert.Equal(action=="delete"?"/api/transport-requests/71":"/api/transport-requests/71/"+action,request.RequestUri!.AbsolutePath);
            if(action=="delete")Assert.Equal("?rowVersion=8",request.RequestUri.Query);
            else
            {
                using var json=JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal(8,json.RootElement.GetProperty("rowVersion").GetInt64());
                if(action=="approve")Assert.True(json.RootElement.GetProperty("acknowledgeOutsideWarning").GetBoolean());
                else Assert.Equal("Lý do",json.RootElement.GetProperty("reason").GetString());
            }
            return new(HttpStatusCode.Conflict){Content=JsonContent.Create(new{detail="Đã thay đổi"})};
        });
        var client=Client(handler);
        await Assert.ThrowsAsync<AuthenticationApiException>(async()=>
        {if(action=="approve")await client.ApproveAsync(71,new(){RowVersion=8,AcknowledgeOutsideWarning=true});else if(action=="reject")await client.RejectAsync(71,new(){RowVersion=8,Reason=" Lý do "});else await client.DeleteDraftAsync(71,8);});
        Assert.Equal(1,handler.Calls);
    }
    [Theory][InlineData(400)][InlineData(401)][InlineData(403)][InlineData(404)][InlineData(409)][InlineData(503)]
    public async Task ReviewErrorsPreserveStructuredDataWithoutRetry(int status)
    {
        var handler=new Handler(_=>Task.FromResult(new HttpResponseMessage((HttpStatusCode)status){Content=JsonContent.Create(new{code="OutsideWarningAcknowledgmentRequired",outcomeUnknown=status==503,warnings=new[]{new TransportRequestReviewWarning("OutsideServiceArea","Cảnh báo mới",[12])},errors=new Dictionary<string,string[]>{{"Reason",["Lý do thiếu"]}}})}));
        var error=await Assert.ThrowsAsync<AuthenticationApiException>(()=>Client(handler).ApproveAsync(1,new(){RowVersion=3}));
        Assert.Equal((HttpStatusCode)status,error.StatusCode);Assert.Single(error.Warnings);Assert.Equal(status==503,error.OutcomeUnknown);Assert.Equal("Lý do thiếu",error.ValidationErrors!["Reason"][0]);Assert.Equal(1,handler.Calls);
    }
    [Fact]public async Task ReviewLostResponseIsUnknownAndNeverRetried()
    {
        var handler=new Handler(_=>throw new HttpRequestException("synthetic disconnect"));
        var error=await Assert.ThrowsAsync<AuthenticationApiException>(()=>Client(handler).DeleteDraftAsync(1,2));Assert.True(error.OutcomeUnknown);Assert.Equal(1,handler.Calls);
    }
}
