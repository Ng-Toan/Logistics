using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Mcp;
namespace Logistics.IntegrationTests.AiAssistant;
public sealed class AiTextPartTests
{
    public static TheoryData<string[],string> Messages=>new()
    {
        { ["Chào bạn",", có cần chọn bốc/dỡ theo từng điểm."],"Chào bạn, có cần chọn bốc/dỡ theo từng điểm." },
        { ["4. **Thời"," gian mong muốn:** Ngày giờ lấy và giao."],"4. **Thời gian mong muốn:** Ngày giờ lấy và giao." },
        { ["Giờ"," ","mong muốn",": ","08:00"],"Giờ mong muốn: 08:00" },
        { ["Chào bạn","\n\n","1. **Thông tin:** Ngày giờ","\n","2. **Liên hệ:** Người nhận"],"Chào bạn\n\n1. **Thông tin:** Ngày giờ\n2. **Liên hệ:** Người nhận" }
    };
    [Theory][MemberData(nameof(Messages))]
    public async Task TextPartsJoinVerbatimWithoutInventingLineBreaks(string[] fragments,string expected)
    {
        var parts=new JsonArray(new JsonObject{["thought"]=true,["text"]="PRIVATE_REASONING"});
        foreach(var text in fragments)parts.Add(new JsonObject{["text"]=text});
        parts.Add(new JsonObject{["thoughtSignature"]="PRIVATE_SIGNATURE"});
        var model=new McpProtocolTests.ScriptModel((_,_)=>new JsonObject{["role"]="model",["parts"]=parts.DeepClone()});
        await using var mcp=await new LogisticsMcpSessionFactory().OpenAsync(_=>Task.CompletedTask,
            (_,_,_)=>Task.FromResult(AiJson.Element(new{})),default);
        var result=await new AiChatOrchestrator(model).RunAsync("fixture",new JsonArray(),mcp,new(),default);
        Assert.Equal(expected,result.Answer);Assert.DoesNotContain("PRIVATE",result.Answer);Assert.Equal(1,model.Calls);
    }
}
