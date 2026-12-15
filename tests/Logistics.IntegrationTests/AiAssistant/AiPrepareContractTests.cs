using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Mcp;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class AiPrepareContractTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task GeminiReceivesNumericSchemaWithNoPrivateFieldsAndAllowsIncompletePayload()
    {
        var invoked = false;
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask, (_, args, _) =>
        {
            invoked = true;
            var p = AiJson.Read<Logistics.Contracts.TransportRequests.CreateTransportRequestDraftRequest>(args.GetProperty("payload").GetRawText());
            Assert.Null(p.CustomerId);
            Assert.Null(Assert.Single(p.Stops).Latitude);
            return Task.FromResult(AiJson.Element(new { ok = true }));
        }, None);
        using var fake = new GeminiReviewProbe();
        await fake.GenerateAsync("Fixture", new(), await session.ListAsync(None), None);
        var schema = fake.Bodies.Single()["tools"]![0]!["functionDeclarations"]!.AsArray()
            .Single(t => t!["name"]!.GetValue<string>() == "prepare_request_draft")!["parametersJsonSchema"]!;
        var payload = schema["properties"]!["payload"]!["properties"]!;
        var fields = payload["stops"]!["items"]!["properties"]!;
        Assert.Equal("number", fields["latitude"]!["type"]![0]!.GetValue<string>());
        Assert.Contains("6 chữ số", fields["longitude"]!["description"]!.GetValue<string>());
        Assert.Equal("integer", payload["customerId"]!["type"]![0]!.GetValue<string>());
        Assert.Equal("date-time", payload["requestedPickupAt"]!["format"]!.GetValue<string>());
        Assert.Equal("PICKUP", fields["stopType"]!["enum"]![0]!.GetValue<string>());
        Assert.DoesNotContain("locationConfirmationToken", schema.ToJsonString());
        Assert.DoesNotContain("windowStartAt", schema.ToJsonString());
        Assert.DoesNotContain("volumeM3", schema.ToJsonString());
        Assert.Equal("number", payload["cargoLots"]!["items"]!["properties"]!["weightKg"]!["type"]![0]!.GetValue<string>());
        var args = Json("""{"payload":{"stops":[{"clientKey":"11111111-1111-4111-8111-111111111111","latitude":null}]}}""");
        Assert.True((await session.CallAsync("prepare_request_draft", args, None)).GetProperty("ok").GetBoolean());
        Assert.True(invoked);
        var output = Environment.GetEnvironmentVariable("LOGISTICS_LOG36_REVIEW_OUTPUT");
        if (output is not null) File.WriteAllText(Path.Combine(output, "fixed-prepare-schema.json"), schema.ToJsonString(new() { WriteIndented = true }));
    }

    [Theory]
    [InlineData("""{"payload":{"stops":[{"clientKey":"11111111-1111-4111-8111-111111111111","latitude":10.123456789}]}}""", "$.payload.stops[0].latitude", "DecimalPrecision")]
    [InlineData("""{"payload":{"stops":[{"clientKey":"11111111-1111-4111-8111-111111111111","locationConfirmationToken":"SYNTHETIC_PRIVATE_VALUE"}]}}""", "$.payload.stops[0].locationConfirmationToken", "UnexpectedField")]
    [InlineData("""{"payload":{"stops":[{"clientKey":" "}]}}""", "$.payload.stops[0].clientKey", "ReferenceFormat")]
    [InlineData("""{"payload":{"cargoLots":[{"weightKg":1500}]}}""", "$.payload.cargoLots[0].clientKey", "Required")]
    [InlineData("""{"payload":{"cargoLots":[{"clientKey":"11111111-1111-4111-8111-111111111111","pickupStopKey":1}]}}""", "$.payload.cargoLots[0].pickupStopKey", "Type")]
    [InlineData("""{"payload":{"cargoLots":[{"clientKey":"11111111-1111-4111-8111-111111111111","weightKg":"1.500 kg"}]}}""", "$.payload.cargoLots[0].weightKg", "Type")]
    [InlineData("""{"payload":{"stops":[{"clientKey":"11111111-1111-4111-8111-111111111111","stopType":"Pickup"}]}}""", "$.payload.stops[0].stopType", "Enum")]
    [InlineData("""{"payload":{"stops":[{"clientKey":"11111111-1111-4111-8111-111111111111","handlingProvider":"OTHER"}]}}""", "$.payload.stops[0].handlingProvider", "Enum")]
    [InlineData("""{"payload":{"stops":[{"clientKey":"11111111-1111-4111-8111-111111111111","handlingProvider":123}]}}""", "$.payload.stops[0].handlingProvider", "Type")]
    [InlineData("""{"payload":{"requestedPickupAt":"2026-12-08T08:00:00"}}""", "$.payload.requestedPickupAt", "Format")]
    [InlineData("""{"payload":{"sourceType":"Excel"}}""", "$.payload.sourceType", "Enum")]
    [InlineData("""{"payload":{"stops":null}}""", "$.payload.stops", "Type")]
    [InlineData("""{"payload":{"SYNTHETIC_PRIVATE_FIELD":"SYNTHETIC_PRIVATE_VALUE"}}""", "$.payload", "UnexpectedField")]
    public async Task McpReportsSafePathAndConstraintBeforeTheHandler(string json, string path, string kind)
    {
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, _, _) => throw new InvalidOperationException("Invalid arguments reached the handler."), None);
        var result = await session.CallAsync("prepare_request_draft", Json(json), None);
        Assert.Equal("InvalidArguments", result.GetProperty("error").GetString());
        var issue = result.GetProperty("argumentIssue");
        Assert.Equal(path, issue.GetProperty("path").GetString());
        Assert.Equal(kind, issue.GetProperty("kind").GetString());
        Assert.NotEmpty(issue.GetProperty("expected").GetString()!);
        Assert.DoesNotContain("SYNTHETIC_PRIVATE", result.GetRawText());
        Assert.DoesNotContain("10.123456789", result.GetRawText());
    }

    [Fact]
    public async Task ChangedValuesWithSameArgumentFailureStopAfterOneRepairOpportunity()
    {
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, _, _) => throw new InvalidOperationException("Invalid arguments reached the handler."), None);
        using var fake = new GeminiReviewProbe { Script = (round, _, body) =>
        {
            if (round > 1) Assert.Contains("$.payload.stops[0].latitude", body["contents"]!.ToJsonString());
            var stop = new JsonObject { ["clientKey"] = "11111111-1111-4111-8111-111111111111", ["latitude"] = 10.1234569m + round / 100000000m };
            return GeminiReviewProbe.Reply(GeminiReviewProbe.Function("prepare_request_draft",
                new() { ["payload"] = new JsonObject { ["stops"] = new JsonArray(stop) } }));
        }};
        var turn = await new AiChatOrchestrator(fake).RunAsync("Fixture", new(), session, new(), None);
        Assert.Equal("NoProgress", turn.StopReason);
        Assert.Equal(2, fake.LogicalCalls);
        Assert.Equal(2, fake.Attempts.Count);
        var failures = turn.Invocations.Where(i => i.Kind == "Tool").ToArray();
        Assert.Equal(2, failures.Length);
        Assert.All(failures, failed =>
        {
            Assert.Equal("InvalidArguments", failed.Code);
            Assert.Equal("$.payload.stops[0].latitude", failed.ArgumentIssue!.Path);
        });
    }

    [Fact]
    public async Task HandlerFailureHasItsOwnOutcome()
    {
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, _, _) => throw new JsonException("SYNTHETIC_SERVER_EXCEPTION_DETAIL"), None);
        var result = await session.CallAsync("prepare_request_draft", Json("""{"payload":{}}"""), None);
        Assert.Equal("ToolFailed", result.GetProperty("error").GetString());
        Assert.DoesNotContain("SYNTHETIC_SERVER_EXCEPTION_DETAIL", result.GetRawText());
    }

    [Theory]
    [InlineData("Với thể tích 4 m³, cần kiểm tra sức chở của xe.")]
    [InlineData("Yêu cầu REQ-000012 đã được tạo ngày 08/12.")]
    [InlineData("Bạn muốn đổi giờ lấy sang lúc nào?")]
    [InlineData("Nếu tạo yêu cầu thì cần kiểm tra thông tin khách trước.")]
    [InlineData("Nếu bản nháp đã được tạo thì bạn có thể kiểm tra lại địa chỉ.")]
    [InlineData("Chưa tạo được yêu cầu. Bạn xác nhận địa chỉ lấy giúp mình nhé.")]
    [InlineData("Bạn nói “Đề xuất đã được tạo.” Mình sẽ kiểm tra lại.")]
    [InlineData("Cách tạo nháp là mở màn hình yêu cầu rồi nhập thông tin vận chuyển.")]
    [InlineData("Nội dung tham khảo: chở 10 bao gạo đến Thủ Đức.")]
    public void GroundingPreservesOrdinaryAnswersAndReads(string answer) =>
        Assert.Equal(answer, AiProposalSpeech.Ground(answer, false, false, false));

    [Theory]
    [InlineData("Tôi đã chuẩn bị bản nháp yêu cầu vận chuyển.")]
    [InlineData("Bạn hãy kiểm tra thông tin trên thẻ và xác nhận nhé.")]
    [InlineData("Đề xuất vừa được chuẩn bị, bạn xem giúp tôi.")]
    [InlineData("Bạn cần điều chỉnh bản nháp yêu cầu vận chuyển vừa rồi không?")]
    [InlineData("Đề xuất đã được tạo. Bạn xác nhận để tiếp tục nhé.")]
    [InlineData("Yêu cầu vận chuyển đã được chuẩn bị, bạn xác nhận để tiếp tục.")]
    [InlineData("Mình đã chuẩn bị yêu cầu vận chuyển cho Tuấn Tess. Bạn xác nhận nhé.")]
    [InlineData("Đã tạo thành công yêu cầu REQ-000099.")]
    [InlineData("**Đề xuất** đã được\n**tạo**.\nBạn xác nhận để tiếp tục nhé.")]
    public void GroundingSuppressesUnsupportedDraftAndCardReferences(string answer) =>
        Assert.Equal(AiProposalSpeech.NoPreview, AiProposalSpeech.Ground(answer, false, false, false));

    [Fact]
    public void GroundingKeepsUsefulTextAroundUnsupportedClaim()
    {
        var answer = "Gạo gồm 10 bao, tổng 1.500 kg. Đề xuất đã được tạo. Bạn xác nhận nhé. Cần thêm số điện thoại điểm lấy.";
        var grounded = AiProposalSpeech.Ground(answer, false, false, true);
        Assert.Equal("Gạo gồm 10 bao, tổng 1.500 kg. Cần thêm số điện thoại điểm lấy.\n\n" + AiProposalSpeech.NoPreview, grounded);
    }

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}
