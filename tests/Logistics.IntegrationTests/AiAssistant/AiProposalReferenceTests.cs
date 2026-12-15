using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Mcp;

namespace Logistics.IntegrationTests.AiAssistant;

// Actual MCP + Gemini HTTP adapter, fake HTTP/model and an in-memory proposal sink.
// No database, host, real Gemini key, geocode provider or application config is used.
public sealed class AiProposalReferenceTests
{
    internal static JsonObject Input() => JsonNode.Parse("""
        {"payload":{"customerId":12,"requestedPickupAt":"2030-12-14T08:00:00+07:00","requestedDeliveryAt":"2030-12-14T13:00:00+07:00",
         "stops":[
          {"clientKey":"lay_1","stopType":"PICKUP","sequenceNumber":1,"address":"Bệnh viện Thủ Đức","contactName":"Anh A","contactPhone":"0987654321"},
          {"clientKey":"lay_2","stopType":"PICKUP","sequenceNumber":2,"address":"Chợ Đầu mối Thủ Đức","contactName":"Chị B","contactPhone":"0912345678"},
          {"clientKey":"giao_1","stopType":"DELIVERY","sequenceNumber":3,"address":"Vincom Thủ Đức","contactName":"Bà C","contactPhone":"0981234567"}],
         "cargoLots":[
          {"clientKey":"33333333-3333-4333-8333-3333333333333","cargoName":"Gạo","unit":"bao","quantity":10,"weightKg":1000,"pickupStopKey":"lay_1","deliveryStopKey":"giao_1"},
          {"clientKey":"lo_2","cargoName":"Quần áo","unit":"thùng","quantity":10,"pickupStopKey":"lay_2","deliveryStopKey":"giao_1"}]}}
        """)!.AsObject();
    private static JsonElement Element(JsonObject value) => AiJson.Element(value);

    [Fact]
    public void BackendAllocatesScopedStableUuidsAndKeepsLinksWhenRowsMoveOrAreEdited()
    {
        var conversation = Guid.NewGuid(); var input = Input();
        var first = AiProposalReferences.Read(Element(input), conversation);
        var retry = AiProposalReferences.Read(Element(input), conversation);
        Assert.Equal(AiJson.Write(first), AiJson.Write(retry));
        Assert.Equal(3, first.Stops.Count); Assert.Equal(2, first.CargoLots.Count);
        Assert.All(first.Stops, s => Assert.NotEqual(Guid.Empty, s.ClientKey));
        Assert.All(first.CargoLots, l => Assert.NotEqual(Guid.Empty, l.ClientKey));
        Assert.Equal(first.Stops[1].ClientKey, first.CargoLots[1].PickupStopKey);
        Assert.Equal(first.Stops[2].ClientKey, first.CargoLots[1].DeliveryStopKey);
        Assert.Null(first.CargoLots[1].WeightKg); Assert.Equal(1000, first.CargoLots[0].WeightKg);
        Assert.Equal(12, first.CustomerId); Assert.All(first.Stops, s => Assert.Null(s.LocationConfirmationToken));
        var moved = input.DeepClone().AsObject();
        var rows = moved["payload"]!["stops"]!.AsArray(); var pickup = rows[0]!.DeepClone(); rows.RemoveAt(0); rows.Insert(1, pickup);
        var reordered = AiProposalReferences.Read(Element(moved), conversation, first);
        Assert.Equal(first.Stops[0].ClientKey, reordered.Stops[1].ClientKey);
        Assert.Equal(first.CargoLots[1].PickupStopKey, reordered.CargoLots[1].PickupStopKey);
        var edit = new JsonObject { ["payload"] = AiProposalToolInput.ModelPayload(first) };
        edit["payload"]!["cargoLots"]![1]!["weightKg"] = 250;
        var changed = AiProposalReferences.Read(Element(edit), conversation, first);
        Assert.Equal(first.CargoLots.Select(l => l.ClientKey), changed.CargoLots.Select(l => l.ClientKey));
        Assert.Equal(250, changed.CargoLots[1].WeightKg);
        Assert.NotEqual(first.Stops[0].ClientKey, AiProposalReferences.Read(Element(input), Guid.NewGuid()).Stops[0].ClientKey);
        Assert.NotEqual(first.CargoLots[1].ClientKey, AiProposalReferences.Read(Element(edit), Guid.NewGuid()).CargoLots[1].ClientKey);
    }

    [Theory]
    [InlineData("unknown", "UnknownReference")]
    [InlineData("duplicateStop", "DuplicateReference")]
    [InlineData("duplicateLot", "DuplicateReference")]
    [InlineData("wrongKind", "ReferenceKind")]
    public async Task AmbiguousOrUnknownLinksAreRejectedBeforeTheHandler(string change, string kind)
    {
        var input = Input(); var p = input["payload"]!;
        if (change == "unknown") p["cargoLots"]![1]!["pickupStopKey"] = "SYNTHETIC_UNKNOWN_REFERENCE";
        if (change == "duplicateStop") p["stops"]![1]!["clientKey"] = "lay_1";
        if (change == "duplicateLot") p["cargoLots"]![1]!["clientKey"] = p["cargoLots"]![0]!["clientKey"]!.DeepClone();
        if (change == "wrongKind") p["cargoLots"]![1]!["pickupStopKey"] = "giao_1";
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, _, _) => throw new InvalidOperationException("Invalid linkage reached the handler."), default);
        var result = await session.CallAsync("prepare_request_draft", Element(input), default);
        Assert.Equal("InvalidArguments", result.GetProperty("error").GetString());
        Assert.Equal(kind, result.GetProperty("argumentIssue").GetProperty("kind").GetString());
        Assert.DoesNotContain("SYNTHETIC_UNKNOWN_REFERENCE", result.GetRawText());
    }

    [Fact]
    public void HandlingProviderAcceptsNullAndOmittedAndModelPayloadOmitsOnlyWhenNull()
    {
        var conversation = Guid.NewGuid();
        var input = Input();
        input["payload"]!["stops"]![0]!["handlingProvider"] = null;
        input["payload"]!["stops"]![1]!["handlingProvider"] = "COMPANY";
        var proposal = AiProposalReferences.Read(Element(input), conversation);
        Assert.Null(proposal.Stops[0].HandlingProvider);
        Assert.Equal("COMPANY", proposal.Stops[1].HandlingProvider);
        Assert.Null(proposal.Stops[2].HandlingProvider);
        var modelPayload = AiProposalToolInput.ModelPayload(proposal);
        Assert.False(modelPayload["stops"]![0]!.AsObject().ContainsKey("handlingProvider"));
        Assert.Equal("COMPANY", modelPayload["stops"]![1]!["handlingProvider"]!.GetValue<string>());
        Assert.False(modelPayload["stops"]![2]!.AsObject().ContainsKey("handlingProvider"));
        var roundTripped = AiProposalReferences.Read(Element(new JsonObject { ["payload"] = modelPayload }), conversation, proposal);
        Assert.Null(roundTripped.Stops[0].HandlingProvider);
        Assert.Equal("COMPANY", roundTripped.Stops[1].HandlingProvider);
    }

    [Fact]
    public void UnspecifiedLinkIsKeptMissingAndIsNeverGuessedFromTheOnlyPickup()
    {
        var input = Input(); input["payload"]!["cargoLots"]![1]!.AsObject().Remove("pickupStopKey");
        var proposal = AiProposalReferences.Read(Element(input), Guid.NewGuid());
        Assert.Equal(Guid.Empty, proposal.CargoLots[1].PickupStopKey);
        Assert.Equal(3, proposal.Stops.Count); Assert.Equal(2, proposal.CargoLots.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoPickupsWithMissingClothingWeightReachTheProposalAndAskForKg(bool structuredRecovery)
    {
        var sink = new ProposalSink();
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask, sink.Call, default);
        using var model = new GeminiReviewProbe { Script = (round, _, _) =>
            structuredRecovery && round == 1 ? Malformed() : GeminiReviewProbe.Reply(structuredRecovery
                ? GeminiReviewProbe.Say(Input().ToJsonString()) : GeminiReviewProbe.Function("prepare_request_draft", Input())) };
        var result = await new AiChatOrchestrator(model).RunAsync("Fixture", new(), session, new(), default, draftContinuation: structuredRecovery);
        Assert.Equal("NeedsInformation", result.StopReason);
        Assert.Contains("Quần áo", result.Answer); Assert.Contains("Tổng khối lượng (kg)", result.Answer);
        Assert.Contains("Chợ Đầu mối Thủ Đức", result.Answer); Assert.DoesNotContain("mã nội bộ", result.Answer);
        Assert.NotNull(sink.Proposal); Assert.Equal(3, sink.Proposal!.Stops.Count); Assert.Equal(2, sink.Proposal.CargoLots.Count);
        Assert.Equal(12, sink.Proposal.CustomerId); Assert.Null(sink.Proposal.CargoLots[1].WeightKg);
        Assert.Equal(1, sink.Prepared); Assert.Equal(structuredRecovery ? 3 : 0, sink.Geocodes);
        Assert.Equal(structuredRecovery ? 2 : 1, model.LogicalCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StructuredRepairIsBoundedAndDoesNotRepeatGeocoding(bool corrected)
    {
        var sink = new ProposalSink(); var bad = Input(); bad["payload"]!["cargoLots"]![1]!["pickupStopKey"] = "not_in_stops";
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask, sink.Call, default);
        using var model = new GeminiReviewProbe { Script = (round, _, _) => round == 1 ? Malformed() :
            GeminiReviewProbe.Reply(GeminiReviewProbe.Say((round == 3 && corrected ? Input() : bad).ToJsonString())) };
        var result = await new AiChatOrchestrator(model).RunAsync("Fixture", new(), session, new(), default, draftContinuation: true);
        Assert.Equal(3, model.LogicalCalls); Assert.Equal(3, sink.Geocodes);
        Assert.Equal(corrected ? 1 : 0, sink.Prepared);
        if (corrected) { Assert.Equal("NeedsInformation", result.StopReason); Assert.Contains("Quần áo", result.Answer); }
        else
        {
            Assert.Equal("NoProgress", result.StopReason); Assert.Contains("dữ liệu kỹ thuật", result.Answer);
            Assert.DoesNotContain("bổ sung dữ kiện", result.Answer); Assert.Null(sink.Proposal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FourthModelCallMalformedAfterThreeGeocodesRecoversWithoutRepeatingThoseCalls(bool repairArguments)
    {
        var sink = new ProposalSink { ReturnCoordinates = true };
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask, sink.Call, default);
        using var model = new GeminiReviewProbe { Script = (round, _, body) =>
        {
            if (round <= 3) return GeminiReviewProbe.Reply(GeminiReviewProbe.Function("geocode_address",
                new() { ["address"] = Input()["payload"]!["stops"]![round - 1]!["address"]!.DeepClone() }));
            if (round == 4) return Malformed();
            Assert.False(body.ContainsKey("tools"));
            Assert.Equal("application/json", body["generationConfig"]!["responseMimeType"]!.GetValue<string>());
            var arguments = Input();
            if (round == 5 && repairArguments) arguments["payload"]!["cargoLots"]![1]!["pickupStopKey"] = "not_in_stops";
            return GeminiReviewProbe.Reply(GeminiReviewProbe.Say(arguments.ToJsonString()));
        }};
        var result = await new AiChatOrchestrator(model).RunAsync("Fixture", new(), session, new(), default, draftContinuation: true);
        Assert.Equal("NeedsInformation", result.StopReason); Assert.Equal(1, sink.Prepared);
        Assert.Equal(3, sink.Geocodes); Assert.Equal(repairArguments ? 6 : 5, model.LogicalCalls);
        Assert.Equal(repairArguments ? 6 : 5, model.Attempts.Count);
        Assert.Equal(3, result.Invocations.Count(i => i.Kind == "Tool" && i.Name == "geocode_address"));
        Assert.Equal(repairArguments ? 2 : 1, result.Invocations.Count(i => i.Kind == "Tool" && i.Name == "prepare_request_draft"));
        Assert.Contains("Quần áo", result.Answer); Assert.Contains("Tổng khối lượng (kg)", result.Answer);
        Assert.Equal(12, sink.Proposal!.CustomerId); Assert.Equal(3, sink.Proposal.Stops.Count); Assert.Equal(2, sink.Proposal.CargoLots.Count);
        Assert.Equal(1000, sink.Proposal.CargoLots[0].WeightKg); Assert.Null(sink.Proposal.CargoLots[1].WeightKg);
        Assert.Equal(sink.Proposal.Stops[1].ClientKey, sink.Proposal.CargoLots[1].PickupStopKey);
        Assert.All(sink.Proposal.Stops, stop => { Assert.NotNull(stop.Latitude); Assert.NotNull(stop.Longitude); Assert.Null(stop.LocationConfirmationToken); });
    }

    [Theory]
    [InlineData("ProviderFailsAgain", 5)]
    [InlineData("ModelBudget", 4)]
    [InlineData("ToolBudget", 4)]
    [InlineData("NotDraftContinuation", 5)]
    public async Task LateMalformedRecoveryRemainsBoundedAndCannotInventAPreparedProposal(string scenario, int expectedCalls)
    {
        var sink = new ProposalSink();
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask, sink.Call, default);
        using var model = new GeminiReviewProbe { Script = (round, _, _) => round <= 3
            ? GeminiReviewProbe.Reply(GeminiReviewProbe.Function("geocode_address", new()
                { ["address"] = Input()["payload"]!["stops"]![round - 1]!["address"]!.DeepClone() }))
            : Malformed() };
        var limits = new AiAssistantOptions { MaxModelCalls = scenario == "ModelBudget" ? 4 : 6,
            MaxToolCalls = scenario == "ToolBudget" ? 3 : 12 };
        var error = await Assert.ThrowsAsync<AiAssistantException>(() => new AiChatOrchestrator(model).RunAsync(
            "Fixture", new(), session, limits, default, draftContinuation: scenario != "NotDraftContinuation"));
        Assert.Equal("IncompleteModelOutput", error.Code); Assert.Equal(expectedCalls, model.LogicalCalls);
        Assert.Equal(3, sink.Geocodes); Assert.Equal(0, sink.Prepared); Assert.Null(sink.Proposal);
    }

    private static HttpResponseMessage Malformed() => new(HttpStatusCode.OK) { Content = new StringContent("""
        {"candidates":[{"finishReason":"MALFORMED_FUNCTION_CALL","content":{"parts":[{"text":"fixture"}]}}]}
        """) };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryMessageEditingPreparedProposalRecoversAndOnlyChangesClothingWeight(bool retry)
    {
        var sink = new ProposalSink();
        await sink.Call("prepare_request_draft", Element(Input()), default);
        var original = AiJson.Write(sink.Proposal!);
        var edit = new JsonObject { ["payload"] = AiProposalToolInput.ModelPayload(sink.Proposal!) };
        edit["payload"]!["cargoLots"]![1]!["weightKg"] = 1000;
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask, sink.Call, default);
        using var model = new GeminiReviewProbe { Script = (round, _, body) =>
        {
            if (round == 1) return Malformed();
            Assert.False(body.ContainsKey("tools"));
            Assert.Contains("Prepared", body["systemInstruction"]!.ToJsonString());
            return GeminiReviewProbe.Reply(GeminiReviewProbe.Say(edit.ToJsonString()));
        }};
        var contents = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = new JsonArray(new JsonObject
            { ["text"] = retry ? "lô 2 là 1000kg" : "trọng lượng là 1000 kg á" }) });
        var result = await new AiChatOrchestrator(model).RunAsync("Fixture", contents, session, new(), default,
            draftContinuation: false, proposalEditing: true);
        Assert.Equal(2, model.LogicalCalls); Assert.Equal(0, sink.Geocodes);
        Assert.Equal(2, sink.Prepared); Assert.NotEqual("IncompleteModelOutput", result.StopReason);
        Assert.Equal(1000, sink.Proposal!.CargoLots[1].WeightKg);
        var actual = AiProposalToolInput.ModelPayload(sink.Proposal);
        actual["cargoLots"]![1]!.AsObject().Remove("weightKg");
        var expected = AiProposalToolInput.ModelPayload(AiJson.Read<CreateTransportRequestDraftRequest>(original));
        expected["cargoLots"]![1]!.AsObject().Remove("weightKg");
        Assert.Equal(expected.ToJsonString(), actual.ToJsonString());
        Assert.Single(result.Invocations, i => i.Kind == "Tool" && i.Name == "prepare_request_draft");
    }

    [Fact]
    public async Task AmbiguousEditCanAskAQuestionWithoutChangingTheProposal()
    {
        var sink = new ProposalSink(); await sink.Call("prepare_request_draft", Element(Input()), default);
        var original = AiJson.Write(sink.Proposal!);
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask, sink.Call, default);
        using var model = new GeminiReviewProbe { Script = (round, _, _) => round == 1 ? Malformed() :
            GeminiReviewProbe.Reply(GeminiReviewProbe.Say("""{"question":"Bạn muốn cập nhật 1000 kg cho lô nào?"}""")) };
        var result = await new AiChatOrchestrator(model).RunAsync("Fixture", new(), session, new(), default, proposalEditing: true);
        Assert.Contains("lô nào", result.Answer); Assert.Equal(original, AiJson.Write(sink.Proposal!));
        Assert.Equal(1, sink.Prepared); Assert.Equal(0, sink.Geocodes);
        Assert.DoesNotContain(result.Invocations, i => i.Kind == "Tool");
    }

    private sealed class ProposalSink
    {
        private readonly Guid conversation = Guid.NewGuid();
        public CreateTransportRequestDraftRequest? Proposal;
        public int Prepared, Geocodes;
        public bool ReturnCoordinates;
        public Task<JsonElement> Call(string name, JsonElement args, CancellationToken ct)
        {
            if (name == "geocode_address")
            {
                Geocodes++;
                var candidates = ReturnCoordinates ? new object[] { new { displayName = args.GetProperty("address").GetString(),
                    coordinate = new { latitude = 10.7m + Geocodes * .01m, longitude = 106.7m } } } : Array.Empty<object>();
                return Task.FromResult(AiJson.Element(new { candidates, locationConfirmed = false }));
            }
            Assert.Equal("prepare_request_draft", name);
            Proposal = AiProposalReferences.Read(args, conversation, Proposal); Prepared++;
            var issues = TransportRequestDraftValidator.Validate(Proposal).SelectMany(pair => pair.Value.Select(message =>
                new AiValidationIssue(pair.Key, "Missing", message))).ToArray();
            var response = new AiProposalResponse(Guid.NewGuid(), 1, new string('a', 64), Proposal,
                new(false, false, issues, [], null), null, "Prepared", null, null, null);
            return Task.FromResult(AiJson.Element(new { interaction = new { state = "NeedsInformation", question = AiDraftIssuePresentation.InformationQuestion(response) },
                draftAction = new AiVerifiedDraftAction("NeedsInformation", response.Id, response.Version, response.Fingerprint, Guid.NewGuid()) }));
        }
    }
}
