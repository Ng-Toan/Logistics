using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.AiAssistant;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class AiConversationPresentationTests
{
    [Fact]
    public void TurnDetailsDistinguishesSameSchemaCorrectionFromStructuredRecoveryAndCustomerState()
    {
        var request = new AiProviderRequestDetails("gemini-diag-v1", "build-fixture", new string('A', 64), "Correction",
            ["search_customers"], 3, 0, 0, 0, 0, 0, 0, new(false, false, false, false));
        var response = new AiProviderResponseDetails(4096, "ProviderToolCallStopped", FinishReason: "MALFORMED_FUNCTION_CALL")
            { Request = request, FinishMessageToolHint = "search_customers" };
        var details = new AiTurnDetails(Guid.NewGuid(), "Retry", null, null, 1, 1, 0, 0, "IncompleteModelOutput", null, null, null,
            [new(Guid.NewGuid(), 1, Guid.NewGuid(), 1, null, 200, "Failed", "IncompleteModelOutput", 10, null, ProviderResponse: response)]);
        var text = AiTurnInfoItem.Create(details).Text;
        Assert.Contains("gemini-diag-v1", text); Assert.Contains("bước Correction", text);
        Assert.Contains("Khách đã chọn: không", text); Assert.Contains("search_customers (gợi ý", text);
        Assert.Contains("Schema AAAAAAAAAAAA", text); Assert.Contains("call/response 0/0", text);
    }
}
