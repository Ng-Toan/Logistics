using System.Text.Json;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Mcp;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class AiPreviewSchemaTests
{
    [Theory]
    [InlineData("{\"startAt\":null}")]
    [InlineData("{\"desiredDeliveryAt\":null}")]
    [InlineData("{\"startAt\":123}")]
    [InlineData("{\"startAt\":\"mai 8 giờ\"}")]
    [InlineData("{\"startAt\":\"2026-12-25T08:00:00\"}")]
    [InlineData("{\"startAt\":\"2026-02-30T08:00:00+07:00\"}")]
    [InlineData("{\"desiredDeliveryAt\":\"2026-12-25T25:00:00+07:00\"}")]
    [InlineData("{\"requestId\":41}")]
    [InlineData("{\"actorId\":1}")]
    [InlineData("{\"payload\":{}}")]
    public async Task ActualMcpRejectsMalformedAmbiguousNullOrUndeclaredOverridesBeforeHandler(string json)
    {
        var called = 0;
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, _, _) => { called++; return Task.FromResult(AiJson.Element(new { unexpected = true })); }, CancellationToken.None);
        var response = await session.CallAsync("preview_transport_plan", JsonDocument.Parse(json).RootElement, CancellationToken.None);
        Assert.Equal("InvalidArguments", response.GetProperty("error").GetString()); Assert.Equal(0, called);
    }
    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"scenarioId":"1ee99758-216c-4611-b55a-aab5e1f1928d","startAt":"2026-12-25T08:00:00+07:00"}""", true)]
    [InlineData("""{"scenarioId":"1ee99758-216c-4611-b55a-aab5e1f1928d","desiredDeliveryAt":"2026-12-25T02:00:00Z","checkDrivers":true}""", true)]
    [InlineData("""{"scenarioId":"1ee99758-216c-4611-b55a-aab5e1f1928d","checkDrivers":true}""", false)]
    [InlineData("{\"startAt\":\"2026-12-25T08:00:00+07:00\"}", true)]
    [InlineData("{\"desiredDeliveryAt\":\"2026-12-25T02:00:00Z\"}", true)]
    public async Task ActualMcpPreservesOmissionAndAcceptsExplicitOffsetDates(string json, bool overridden)
    {
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, args, _) => Task.FromResult(AiJson.Element(new { overridden = AiToolCatalog.ReadPreview(args).HasOverrides })), CancellationToken.None);
        var tools = await session.ListAsync(CancellationToken.None);
        var preview = tools.Single(t => t.Name == "preview_transport_plan");
        Assert.Equal(new[] { "areaOnly", "checkDrivers", "desiredDeliveryAt", "requestCode", "scenarioId", "startAt", "suggestOrder", "useOriginal" },
            preview.Schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).OrderBy(name => name));
        var response = await session.CallAsync("preview_transport_plan", JsonDocument.Parse(json).RootElement, CancellationToken.None);
        Assert.Equal(overridden, response.GetProperty("overridden").GetBoolean());
    }

    [Theory]
    [InlineData("""{"suggestOrder":true,"useOriginal":true}""", "$.scenarioId")]
    [InlineData("""{"checkDrivers":true,"useOriginal":true}""", "$.scenarioId")]
    [InlineData("""{"areaOnly":true}""", "$.areaOnly")]
    [InlineData("""{}""", "$.scenarioId")]
    public async Task ActualMcpExplainsConflictingOrIncompleteScenarioOptions(string options, string path)
    {
        var args = System.Text.Json.Nodes.JsonNode.Parse(options)!.AsObject();
        args["scenarioId"] = Guid.NewGuid();
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, _, _) => throw new InvalidOperationException("Invalid combinations must not reach the handler."), CancellationToken.None);
        var response = await session.CallAsync("preview_transport_plan", AiJson.Element(args), CancellationToken.None);
        Assert.Equal("InvalidArguments", response.GetProperty("error").GetString());
        var issue = response.GetProperty("argumentIssue");
        Assert.Equal(path, issue.GetProperty("path").GetString());
        Assert.NotEmpty(issue.GetProperty("expected").GetString()!);
    }
}
