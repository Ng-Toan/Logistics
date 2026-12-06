using Logistics.Infrastructure.AiAssistant;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class AiWorkflowIntentTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"goal":"Lookup","intent":"Observe","changeCustomer":false}""")]
    [InlineData("""{"goal":"Clarify","pendingIntent":"NewDraft","changeCustomer":true,"viewedCustomerId":null}""")]
    public void OldWorkflowWithoutViewedCustomerRestoresNoSelection(string json) =>
        Assert.Null(AiWorkflow.Read(json).ViewedCustomerId);

    [Fact]
    public void OldWorkflowRetainsOnlyViewedCustomer()
    {
        var restored = AiWorkflow.Read("""{"goal":"Clarify","changeCustomer":true,"pendingIntent":"ContinueDraft","viewedCustomerId":42}""");
        Assert.Equal(42, restored.ViewedCustomerId);
        Assert.Equal("""{"viewedCustomerId":42}""", AiJson.Write(restored));
    }
}
