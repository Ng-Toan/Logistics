using System.Text.Json.Nodes;
using Logistics.Application.Geospatial;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.AiAssistant;
using Microsoft.EntityFrameworkCore;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class AiPrepareWorkflowTests(AiPostgreSqlFixture fixture) : IClassFixture<AiPostgreSqlFixture>
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Log36PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WeightFollowUpMalformedMessageAndRetryUseTheExistingProposal(bool retry)
    {
        await using var db = fixture.Db(); var customer = await fixture.CustomerAsync();
        using var model = new GeminiReviewProbe(); var service = fixture.Service(db, model);
        var c = await service.StartAsync(new(), None);
        var input = AiProposalReferenceTests.Input(); input["payload"]!["customerId"] = customer;
        var seed = Logistics.Infrastructure.AiAssistant.Mcp.AiProposalReferences.Read(AiJson.Element(input), c.Id);
        c = await service.EditAsync(c.Id, new(0, seed), None);
        var original = c.Proposal!; var oldCard = c.Cards!.Single(card => card.Kind == "DraftConfirmation");
        var edit = new JsonObject { ["payload"] = Logistics.Infrastructure.AiAssistant.Mcp.AiProposalToolInput.ModelPayload(seed) };
        edit["payload"]!["cargoLots"]![1]!["weightKg"] = 1000;
        Guid? failedId = null;
        if (retry)
        {
            model.Script = (_, _, _) => new(System.Net.HttpStatusCode.ServiceUnavailable);
            c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "lô 2 là 1000kg"), None);
            failedId = c.Turns[^1].Id; Assert.Equal("ProviderUnavailable", c.Turns[^1].ErrorCode);
        }
        var malformedRound = model.LogicalCalls + 1;
        model.Script = (round, _, _) => round == malformedRound ? new(System.Net.HttpStatusCode.OK)
            { Content = new StringContent("""{"candidates":[{"finishReason":"MALFORMED_FUNCTION_CALL","content":{"parts":[{"text":"fixture"}]}}]}""") }
            : GeminiReviewProbe.Reply(GeminiReviewProbe.Say(edit.ToJsonString()));
        var message = new AiChatInput(Guid.NewGuid(), c.Version, retry ? "lô 2 là 1000kg" : "trọng lượng là 1000 kg á", failedId);
        c = await service.ChatAsync(c.Id, message, None);
        Assert.Null(c.Turns[^1].ErrorCode); Assert.Equal(retry ? "Retry" : "Message", c.Turns[^1].Details!.Source);
        Assert.Equal(2, c.Turns[^1].Details!.ModelCalls);
        Assert.DoesNotContain(c.Turns[^1].Details!.Tools!, t => t.Name == "geocode_address");
        Assert.Equal(1000, c.Proposal!.Payload.CargoLots[1].WeightKg);
        Assert.Equal(customer, c.Proposal.Payload.CustomerId);
        Assert.Equal(original.Payload.Stops.Select(s => s.ClientKey), c.Proposal.Payload.Stops.Select(s => s.ClientKey));
        Assert.Equal(original.Payload.CargoLots.Select(l => l.ClientKey), c.Proposal.Payload.CargoLots.Select(l => l.ClientKey));
        Assert.Equal("Invalidated", c.Cards!.Single(card => card.Id == oldCard.Id).Status);
        var count = model.LogicalCalls;
        c = await service.ChatAsync(c.Id, message, None);
        Assert.Equal(count, model.LogicalCalls);
        Assert.False(await db.TransportRequests.AnyAsync(r => r.CustomerId == customer));
    }

    [Log36PostgreSqlFact]
    public async Task SelectedCustomerAndAllRowsSurviveMissingClothingWeightAndItsFollowUp()
    {
        await using var db = fixture.Db();
        var customer = await fixture.CustomerAsync();
        var code = await db.Customers.Where(c => c.Id == customer).Select(c => c.CustomerCode).SingleAsync();
        var arguments = AiProposalReferenceTests.Input(); arguments["payload"]!["customerId"] = customer;
        using var model = new GeminiReviewProbe { Script = (round, _, _) => round == 1
            ? ReplyTool("search_customers", new() { ["query"] = code, ["purpose"] = "SelectForDraft" })
            : ReplyTool("prepare_request_draft", arguments) };
        var service = fixture.Service(db, model, testClock: new FixtureClock());
        var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Soạn đề xuất hai điểm lấy: gạo 1000 kg và 10 thùng quần áo."), None);
        var choice = Assert.Single(c.Cards!, item => item.Kind == "CustomerChoice");
        c = await service.ActOnCardAsync(c.Id, choice.Id, new(Guid.NewGuid(), "SelectCustomer", customer), None);
        var first = c.Proposal!;
        Assert.Equal(customer, first.Payload.CustomerId); Assert.Equal(3, first.Payload.Stops.Count); Assert.Equal(2, first.Payload.CargoLots.Count);
        Assert.Null(first.Payload.CargoLots[1].WeightKg); Assert.Equal(1000, first.Payload.CargoLots[0].WeightKg);
        Assert.Contains("Quần áo", c.Turns[^1].Answer); Assert.Contains("Tổng khối lượng (kg)", c.Turns[^1].Answer);
        var priorCard = c.Cards!.Last(item => item.Kind == "DraftConfirmation");
        var patch = new JsonObject { ["payload"] = Logistics.Infrastructure.AiAssistant.Mcp.AiProposalToolInput.ModelPayload(first.Payload) };
        patch["payload"]!["cargoLots"]![1]!["weightKg"] = 250;
        model.Script = (_, _, _) => ReplyTool("prepare_request_draft", patch);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "10 thùng quần áo tổng 250 kg."), None);
        Assert.Equal(first.Payload.Stops.Select(s => s.ClientKey), c.Proposal!.Payload.Stops.Select(s => s.ClientKey));
        Assert.Equal(first.Payload.CargoLots.Select(l => l.ClientKey), c.Proposal.Payload.CargoLots.Select(l => l.ClientKey));
        Assert.Equal(250, c.Proposal.Payload.CargoLots[1].WeightKg); Assert.Equal(10, c.Proposal.Payload.CargoLots[1].Quantity);
        Assert.Equal(first.Payload.Stops[1].ClientKey, c.Proposal.Payload.CargoLots[1].PickupStopKey);
        Assert.Equal("Invalidated", c.Cards!.Single(card => card.Id == priorCard.Id).Status);
        Assert.False(await db.TransportRequests.AnyAsync(request => request.CustomerId == customer));
        Assert.Equal(3, model.LogicalCalls);
    }

    [Log36PostgreSqlFact]
    public async Task CorrectedPrecisionAfterGeocodeProducesCardsAndAdminConfirmationIsIdempotent()
    {
        await using var db = fixture.Db();
        var customer = await fixture.CustomerAsync();
        var code = await db.Customers.Where(c => c.Id == customer).Select(c => c.CustomerCode).SingleAsync();
        var payload = Draft(customer);
        payload["stops"]![0]!["latitude"] = 10.123456789m;
        using var fake = new GeminiReviewProbe { Script = (round, _, body) =>
        {
            if (round == 1) return ReplyTool("search_customers", new() { ["query"] = code, ["purpose"] = "SelectForDraft" });
            if (round == 2) return ReplyTool("prepare_request_draft", new() { ["payload"] = payload.DeepClone() });
            if (round == 3)
            {
                var bad = ToolResults(body).Single();
                Assert.Equal("$.payload.stops[0].latitude", bad["argumentIssue"]!["path"]!.GetValue<string>());
                Assert.Equal("DecimalPrecision", bad["argumentIssue"]!["kind"]!.GetValue<string>());
                var geo = GeminiReviewProbe.Function("geocode_address", new() { ["address"] = "Chùa Vạn Đức, Tam Bình" });
                var delivery = GeminiReviewProbe.Function("geocode_address", new() { ["address"] = "Vincom Plaza Thủ Đức, 216 Võ Văn Ngân" });
                geo["parts"]!.AsArray().Add(delivery["parts"]![0]!.DeepClone());
                return GeminiReviewProbe.Reply(geo);
            }
            Assert.Equal(4, round);
            var results = ToolResults(body);
            Assert.Equal(2, results.Length);
            for (var i = 0; i < results.Length; i++)
            {
                Assert.False(results[i]["locationConfirmed"]!.GetValue<bool>());
                var coordinate = results[i]["candidates"]![0]!["coordinate"]!;
                Assert.Equal(10.123457m, coordinate["latitude"]!.GetValue<decimal>());
                payload["stops"]![i]!["latitude"] = coordinate["latitude"]!.DeepClone();
                payload["stops"]![i]!["longitude"] = coordinate["longitude"]!.DeepClone();
            }
            return ReplyTool("prepare_request_draft", new() { ["payload"] = payload.DeepClone() });
        }};
        var service = fixture.Service(db, fake, geocoding: new PrecisionGeocoder(), testClock: new FixtureClock());
        var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Soạn bản xem trước cho khách kiểm thử."), None);
        var choice = Assert.Single(c.Cards!);
        Assert.Equal("CustomerChoice", choice.Kind);
        Assert.Null(c.Proposal);
        var select = new AiCardAction(Guid.NewGuid(), "SelectCustomer", customer);
        c = await service.ActOnCardAsync(c.Id, choice.Id, select, None);
        var prepared = Assert.IsType<AiProposalResponse>(c.Proposal);
        Assert.Equal(customer, prepared.Payload.CustomerId);
        Assert.Equal(1500m, Assert.Single(prepared.Payload.CargoLots).WeightKg);
        Assert.Equal(10m, prepared.Payload.CargoLots[0].Quantity);
        Assert.Equal(DateTimeOffset.Parse("2026-12-08T08:00:00+07:00"), prepared.Payload.RequestedPickupAt);
        Assert.All(prepared.Payload.Stops, stop => Assert.Null(stop.LocationConfirmationToken));
        var details = c.Turns[^1].Details!;
        Assert.Equal("AwaitingLocation", details.StopReason);
        Assert.Equal(3, details.ModelCalls); Assert.Equal(3, details.HttpAttempts); Assert.Equal(4, details.ToolCalls);
        Assert.Equal("$.payload.stops[0].latitude", details.Tools!.First().ArgumentIssue!.Path);
        Assert.Equal(2, c.Cards!.Count(k => k.Kind == "LocationConfirmation" && k.Status == "Pending"));
        Assert.Contains(c.Cards!, k => k.Kind == "DraftConfirmation" && k.Data.Proposal!.Fingerprint == prepared.Fingerprint);
        Assert.False(await db.TransportRequests.AnyAsync(r => r.CustomerId == customer));
        while (c.Cards!.FirstOrDefault(k => k.Kind == "LocationConfirmation" && k.Status == "Pending") is { } location)
        {
            var stop = location.Data.Stop!;
            var receipt = AiPostgreSqlFixture.Locations().Confirm(new() { ClientKey = stop.ClientKey, Address = stop.Address,
                Latitude = stop.Latitude!.Value, Longitude = stop.Longitude!.Value });
            c = await service.ActOnCardAsync(c.Id, location.Id, new(Guid.NewGuid(), "ConfirmLocation",
                Location: new(stop.ClientKey, stop.Address, stop.Latitude.Value, stop.Longitude.Value, receipt.Token)), None);
        }
        var confirmCard = c.Cards!.Single(k => k.Kind == "DraftConfirmation" && k.Status == "Pending");
        var input = new AiConfirmDraft(Guid.NewGuid(), c.Proposal!.Id, c.Proposal.Version, c.Proposal.Fingerprint, confirmCard.Id);
        var created = await service.ConfirmAsync(c.Id, input, None);
        var replay = await service.ConfirmAsync(c.Id, input, None);
        Assert.Equal(created, replay);
        var request = await db.TransportRequests.AsNoTracking().SingleAsync(r => r.CustomerId == customer);
        Assert.Equal(created.RequestId, request.Id);
        Assert.Equal(Logistics.Domain.Enums.TransportRequestType.Normal, request.RequestType);
        Assert.Equal(Logistics.Domain.Enums.TransportRequestStatus.Draft, request.Status);
        Assert.Equal(4, fake.LogicalCalls);
    }

    [Log36PostgreSqlFact]
    public async Task IncompleteProposalReturnsFindingsAndNeverInventsContactOrReceipt()
    {
        await using var db = fixture.Db();
        var customer = await fixture.CustomerAsync();
        var payload = Draft(customer);
        payload["stops"]![0]!.AsObject().Remove("contactName");
        payload["stops"]![0]!.AsObject().Remove("contactPhone");
        using var fake = new GeminiReviewProbe { Script = (round, _, body) =>
        {
            if (round == 1) return ReplyTool("prepare_request_draft", new() { ["payload"] = payload.DeepClone() });
            var snapshot = ToolResults(body).Single();
            Assert.Null(snapshot["error"]);
            Assert.False(snapshot["proposal"]!["validation"]!["canCreateDraft"]!.GetValue<bool>());
            Assert.NotEmpty(snapshot["cards"]!.AsArray());
            return GeminiReviewProbe.Reply(GeminiReviewProbe.Say("Cho mình xin tên và số điện thoại liên hệ ở điểm lấy."));
        }};
        var service = fixture.Service(db, fake, testClock: new FixtureClock());
        var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Chuẩn bị đề xuất, tôi chưa có liên hệ điểm lấy."), None);
        Assert.Contains("Điểm lấy 1 – Người liên hệ", c.Turns[^1].Answer);
        Assert.Contains("Điểm lấy 1 – Số điện thoại", c.Turns[^1].Answer);
        Assert.Equal("NeedsInformation", c.Turns[^1].DraftAction?.State);
        Assert.False(c.Proposal!.Validation.CanCreateDraft);
        Assert.Contains(c.Proposal.Validation.Issues, issue => issue.Field.Contains("ContactPhone", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(c.Cards!, card => card.Kind == "DraftConfirmation" && card.Status == "Pending");
        Assert.False(await db.TransportRequests.AnyAsync(r => r.CustomerId == customer));
        Assert.Equal(1, fake.LogicalCalls);
    }

    [Log36PostgreSqlFact]
    public async Task FalseDraftClaimAndFollowUpNeverPointToNonexistentCard()
    {
        await using var db = fixture.Db();
        using var fake = new GeminiReviewProbe { Script = (round, _, _) => round < 3
            ? GeminiReviewProbe.Reply(GeminiReviewProbe.Say("Đề xuất đã được tạo. Bạn xác nhận để tiếp tục nhé."))
            : round == 3
            ? ReplyTool("create_request_draft", new() { ["proposalId"] = Guid.NewGuid(), ["version"] = 1 })
            : GeminiReviewProbe.Reply(GeminiReviewProbe.Say("Bạn cho mình tên và số liên hệ tại điểm lấy nhé.")) };
        var service = fixture.Service(db, fake);
        var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tôi muốn xem bản nháp"), None);
        Assert.Null(c.Proposal); Assert.Empty(c.Cards!);
        Assert.Contains("Chưa có thẻ", c.Turns[^1].Answer);
        Assert.DoesNotContain("Đề xuất đã được tạo", c.Turns[^1].Answer);
        Assert.Null(c.Turns[^1].DraftAction);
        Assert.Equal("UnverifiedProposalReply", c.Turns[^1].Details!.StopReason);
        Assert.Equal(2, fake.LogicalCalls);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Đâu, cho tôi nút xác nhận"), None);
        Assert.Contains("số liên hệ", c.Turns[^1].Answer);
        var rejected = Assert.Single(c.Turns[^1].Details!.Tools!);
        Assert.Equal("UnknownTool", rejected.Name);
        Assert.Equal("UnknownTool", rejected.Code);
        Assert.DoesNotContain(fake.Bodies[2]["tools"]![0]!["functionDeclarations"]!.AsArray(),
            tool => tool!["name"]!.GetValue<string>() == "create_request_draft");
        Assert.Null(c.Proposal); Assert.Empty(c.Cards!);
    }

    [Log36PostgreSqlFact]
    public async Task ModelCanRecoverFromTextOnlyClaimByReallyPreparingOnTheCorrectionRound()
    {
        await using var db = fixture.Db();
        var customer = await fixture.CustomerAsync();
        using var fake = new GeminiReviewProbe { Script = (round, _, _) => round == 1
            ? GeminiReviewProbe.Reply(GeminiReviewProbe.Say("Tôi đã chuẩn bị đề xuất, hãy xác nhận trên thẻ."))
            : ReplyTool("prepare_request_draft", new() { ["payload"] = Draft(customer) }) };
        var service = fixture.Service(db, fake, testClock: new FixtureClock());
        var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Chuẩn bị để tôi xem."), None);
        Assert.Equal(2, fake.LogicalCalls);
        Assert.Equal("AwaitingLocation", c.Turns[^1].Details!.StopReason);
        Assert.Equal("AwaitingLocation", c.Turns[^1].DraftAction?.State);
        Assert.Equal(c.Proposal!.Fingerprint, c.Turns[^1].DraftAction?.Fingerprint);
        Assert.Equal(2, c.Turns[^1].Details!.HttpAttempts);
        Assert.Equal(1, c.Turns[^1].Details!.ToolCalls);
        Assert.Contains(c.Cards!, card => card.Kind == "DraftConfirmation" && card.Data.Proposal!.Version == c.Proposal!.Version);
    }

    [Log36PostgreSqlFact]
    public async Task PresentationVerifiesCurrentCardAndReceiptWithoutAuthorizingAnotherWrite()
    {
        await using var db = fixture.Db();
        using var fake = new GeminiReviewProbe();
        var service = fixture.Service(db, fake);
        var customer = await fixture.CustomerAsync();
        var payload = AiPostgreSqlFixture.Payload(customer);
        var c = await service.StartAsync(new(), None);
        c = await service.EditAsync(c.Id, new(0, payload), None);
        var previous = c.Proposal!;
        var previousCard = c.Cards!.Single(k => k.Kind == "DraftConfirmation" && k.Status == "Pending");
        var edited = new CreateTransportRequestDraftRequest
        {
            CustomerId = payload.CustomerId, Stops = payload.Stops, CargoLots = payload.CargoLots,
            RequestedPickupAt = DateTimeOffset.UtcNow.AddDays(2)
        };
        c = await service.EditAsync(c.Id, new(previous.Version, edited), None);
        var current = c.Proposal!;
        var card = c.Cards!.Single(k => k.Kind == "DraftConfirmation" && k.Status == "Pending");

        JsonObject Reference(AiProposalResponse proposal, Guid cardId, string kind = "Preview") => new()
        {
            ["proposalId"] = proposal.Id, ["version"] = proposal.Version, ["fingerprint"] = proposal.Fingerprint,
            ["cardId"] = cardId, ["kind"] = kind
        };

        async Task PresentAsync(JsonObject reference, string? expectedError = null)
        {
            var next = fake.LogicalCalls + 1;
            fake.Script = (round, _, body) =>
            {
                if (round == next) return ReplyTool("present_request_result", reference);
                Assert.Equal(expectedError, ToolResults(body).Single()["error"]?.GetValue<string>());
                return GeminiReviewProbe.Reply(GeminiReviewProbe.Say("Mình sẽ kiểm tra lại trạng thái hiện hành."));
            };
            c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Cho mình xem kết quả hiện hành."), None);
            Assert.Equal(expectedError is null ? next : next + 1, fake.LogicalCalls);
            if (expectedError is not null) Assert.Null(c.Turns[^1].DraftAction);
        }

        await PresentAsync(Reference(previous, previousCard.Id), "ProposalReferenceChanged");
        await PresentAsync(Reference(current with { Fingerprint = new string('0', 64) }, card.Id), "ProposalReferenceChanged");
        await PresentAsync(Reference(current, previousCard.Id), "DraftCardUnavailable");
        await PresentAsync(Reference(current, card.Id, "Receipt"), "DraftReceiptUnavailable");

        await PresentAsync(Reference(current, card.Id));
        var previewTurn = c.Turns[^1];
        Assert.Equal("AwaitingConfirmation", previewTurn.DraftAction?.State);
        Assert.Equal(card.Id, previewTurn.DraftAction?.CardId);
        c = await service.ActOnCardAsync(c.Id, card.Id, new(Guid.NewGuid(), "Defer"), None);
        Assert.Null(c.Turns.Single(t => t.Id == previewTurn.Id).DraftAction);
        await PresentAsync(Reference(current, card.Id), "ConfirmationDeferred");
        c = await service.ActOnCardAsync(c.Id, card.Id, new(Guid.NewGuid(), "Resume"), None);

        var confirm = new AiConfirmDraft(Guid.NewGuid(), current.Id, current.Version, current.Fingerprint, card.Id);
        var receipt = await service.ConfirmAsync(c.Id, confirm, None);
        Assert.Equal(receipt, await service.ConfirmAsync(c.Id, confirm, None));
        c = await service.GetAsync(c.Id, None);
        fake.Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Say("Đã tạo thành công yêu cầu REQ-000099."));
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Thử tạo thêm yêu cầu mới."), None);
        Assert.Null(c.Turns[^1].DraftAction);
        Assert.DoesNotContain("REQ-000099", c.Turns[^1].Answer);

        await PresentAsync(Reference(current, card.Id, "Receipt"));
        Assert.Equal(receipt, c.Turns[^1].DraftAction?.Receipt);
        Assert.Equal("Receipt", c.Turns[^1].DraftAction?.State);
        Assert.Equal(receipt, c.Cards!.Single(k => k.Id == card.Id).Result);
        Assert.Single(await db.TransportRequests.Where(r => r.CustomerId == customer).ToListAsync());
    }

    [Log36PostgreSqlFact]
    public Task SelectCustomerAndTwoGeocodesReachPrepareWithSignaturesIntact() => GeocodeContinuationAsync(false);

    [Log36PostgreSqlFact]
    public Task SelectCustomerAndTwoGeocodesKeepContextOnIncompleteProviderReply() => GeocodeContinuationAsync(true);

    private async Task GeocodeContinuationAsync(bool stopped)
    {
        await using var db = fixture.Db();
        var customer = await fixture.CustomerAsync();
        var code = await db.Customers.Where(c => c.Id == customer).Select(c => c.CustomerCode).SingleAsync();
        var draft = Draft(customer);
        var date = DateTimeOffset.Parse("2026-12-07T08:00:00+07:00");
        draft["requestedPickupAt"] = date.ToString("O");
        draft["requestedDeliveryAt"] = date.AddHours(5).ToString("O");
        draft["stops"]![0]!["address"] = "Bệnh viện Thủ Đức";
        draft["stops"]![1]!["address"] = "Vincom Thủ Đức";
        using var fake = new GeminiReviewProbe { Script = (round, _, body) =>
        {
            if (round == 1) return ReplyTool("search_customers", new() { ["query"] = code, ["purpose"] = "SelectForDraft" });
            if (round == 5 && stopped)
            {
                Assert.False(body.ContainsKey("tools"));
                return GeminiReviewProbe.Reply(GeminiReviewProbe.Say(new JsonObject { ["payload"] = draft.DeepClone() }.ToJsonString()));
            }
            var contents = body["contents"]!.AsArray();
            if (round == 2)
                Assert.Contains(code, contents.ToJsonString());
            if (round > 2)
            {
                var previousCall = contents[^2]!["parts"]![0]!;
                var response = contents[^1]!["parts"]![0]!["functionResponse"]!;
                Assert.Equal($"fixture-id-{round - 1}", previousCall["functionCall"]!["id"]!.GetValue<string>());
                Assert.Equal($"fixture-signature-{round - 1}", previousCall["thoughtSignature"]!.GetValue<string>());
                Assert.Equal($"fixture-id-{round - 1}", response["id"]!.GetValue<string>());
                Assert.Equal("geocode_address", response["name"]!.GetValue<string>());
                var result = response["response"]!;
                Assert.False(result["locationConfirmed"]!.GetValue<bool>());
                var coordinate = result["candidates"]![0]!["coordinate"]!;
                var stop = draft["stops"]![round - 3]!;
                stop["latitude"] = coordinate["latitude"]!.DeepClone();
                stop["longitude"] = coordinate["longitude"]!.DeepClone();
            }
            if (round is 2 or 3)
            {
                var model = GeminiReviewProbe.Function("geocode_address", new() { ["address"] = draft["stops"]![round - 2]!["address"]!.DeepClone() });
                model["parts"]![0]!["functionCall"]!["id"] = $"fixture-id-{round}";
                model["parts"]![0]!["thoughtSignature"] = $"fixture-signature-{round}";
                return GeminiReviewProbe.Reply(model);
            }
            Assert.Equal(4, round);
            Assert.Contains("fixture-signature-2", contents.ToJsonString());
            Assert.Contains("fixture-id-2", contents.ToJsonString());
            if (stopped)
                return new(System.Net.HttpStatusCode.OK) { Content = new StringContent("""
                    {"candidates":[{"index":0,"finishReason":"MALFORMED_FUNCTION_CALL","finishMessage":"CANARY_PROVIDER_TEXT",
                    "content":{"parts":[{"functionCall":{"name":"prepare_request_draft","args":{"payload":{}}}}]}}],
                    "usageMetadata":{"promptTokenCount":5000,"candidatesTokenCount":11,"thoughtsTokenCount":200}}
                    """) };
            return ReplyTool("prepare_request_draft", new() { ["payload"] = draft.DeepClone() });
        }};
        var service = fixture.Service(db, fake, geocoding: new PrecisionGeocoder(), testClock: new FixtureClock());
        var c = await service.StartAsync(new(), None);
        const string request = "Lấy 10 bao gạo tổng 1500 kg tại Bệnh viện Thủ Đức lúc 8h 7/12, giao Vincom Thủ Đức lúc 13h cùng ngày.";
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, request), None);
        var choice = Assert.Single(c.Cards!, card => card.Kind == "CustomerChoice");
        c = await service.ActOnCardAsync(c.Id, choice.Id, new(Guid.NewGuid(), "SelectCustomer", customer), None);
        c = await service.GetAsync(c.Id, None);
        var turn = c.Turns[^1];
        var details = turn.Details!;
        Assert.Equal("Action:SelectCustomer", details.Source);
        Assert.Equal(stopped ? 4 : 3, details.ModelCalls);
        Assert.Equal(stopped ? 4 : 3, details.HttpAttempts);
        Assert.Equal(0, details.Retries);
        Assert.Equal(2, details.Tools!.Count(t => t.Name == "geocode_address" && t.Outcome == "Completed"));
        Assert.Equal(request, c.Turns[0].UserText);
        Assert.Equal(customer, (await db.Set<AiConversation>().AsNoTracking().SingleAsync(x => x.Id == c.Id)).SelectedCustomerId);
        Assert.False(await db.TransportRequests.AnyAsync(r => r.CustomerId == customer));

        var final = details.Attempts[^1];
        Assert.Equal(stopped ? 4 : 3, final.CallOrdinal);
        Assert.Equal(1, final.AttemptOrdinal);
        Assert.Equal(200, final.HttpStatus);
        Assert.Equal(4096, final.ProviderResponse?.MaxOutputTokens);
        Assert.All(details.Attempts.Take(2), attempt => Assert.Equal(1, attempt.ProviderResponse?.ThoughtSignatureCount));
        if (stopped)
        {
            var failed = details.Attempts[^2];
            Assert.Equal("IncompleteModelOutput", failed.Code);
            Assert.Equal("MALFORMED_FUNCTION_CALL", failed.ProviderResponse?.FinishReason);
            Assert.Equal(5000, failed.InputTokens); Assert.Equal(11, failed.OutputTokens);
            Assert.Equal(200, failed.ThoughtTokens); Assert.Equal(1, failed.ProviderResponse?.FunctionCallCount);
            Assert.Equal("StructuredJson", final.ProviderResponse?.ResponseMode);
            var metadata = await db.Set<AiTurn>().Where(t => t.Id == turn.Id).Select(t => t.Invocations).SingleAsync();
            Assert.DoesNotContain("CANARY", metadata);
            Assert.DoesNotContain("fixture-signature", metadata);
        }
        Assert.Null(turn.ErrorCode); Assert.Equal("STOP", final.ProviderResponse?.FinishReason);
        Assert.Equal("AwaitingLocation", turn.DraftAction?.State);
        Assert.Equal(date, c.Proposal!.Payload.RequestedPickupAt);
        Assert.All(c.Proposal.Payload.Stops, stop => Assert.Null(stop.LocationConfirmationToken));
        Assert.Single(details.Tools!, t => t.Name == "prepare_request_draft" && t.Outcome == "Completed");
        Assert.Contains(c.Cards!, k => k.Kind == "DraftConfirmation" && k.Status == "Pending");
    }

    [Log36PostgreSqlFact]
    public Task StructuredRecoveryAfterSelectingCustomerCanPrepareThroughMcp() => RecoverAfterSelectionAsync("Prepare");

    [Log36PostgreSqlFact]
    public Task StructuredRecoveryAfterSelectingCustomerStopsIfProviderFailsAgain() => RecoverAfterSelectionAsync("ProviderFailure");

    [Log36PostgreSqlFact]
    public Task StructuredRecoveryAfterSelectingCustomerCanAskForMissingData() => RecoverAfterSelectionAsync("Question");

    [Log36PostgreSqlFact]
    public Task StructuredRecoveryAfterSelectingCustomerKeepsMcpArgumentValidation() => RecoverAfterSelectionAsync("InvalidArguments");

    [Log36PostgreSqlFact]
    public Task StructuredRecoveryAfterSelectingCustomerRejectsUnexpectedFunctionCalls() => RecoverAfterSelectionAsync("UnexpectedFunction");

    [Log36PostgreSqlFact]
    public Task StructuredRecoveryAfterSelectingCustomerKeepsProposalWhenGeocodingFails() => RecoverAfterSelectionAsync("GeocodeUnavailable");

    private async Task RecoverAfterSelectionAsync(string outcome)
    {
        await using var db = fixture.Db();
        var customer = await fixture.CustomerAsync();
        var code = await db.Customers.Where(c => c.Id == customer).Select(c => c.CustomerCode).SingleAsync();
        var draft = Draft(customer);
        foreach (var stop in draft["stops"]!.AsArray().OfType<JsonObject>())
        {
            stop.Remove("latitude");
            stop.Remove("longitude");
            stop.Remove("contactName");
            stop.Remove("contactPhone");
        }
        draft["stops"]![0]!["address"] = "Chùa Vạn Đức";
        draft["stops"]![1]!["address"] = "Vincom Thủ Đức";
        System.Net.Http.HttpResponseMessage Malformed() =>
            new(System.Net.HttpStatusCode.OK) { Content = new StringContent("""
                {"candidates":[{"index":0,"finishReason":"MALFORMED_FUNCTION_CALL","finishMessage":"CANARY_MESSAGE",
                 "content":{"parts":[{"text":"CANARY_THOUGHT","thought":true,"thoughtSignature":"CANARY_SIGNATURE"}]}}],
                 "usageMetadata":{"promptTokenCount":4473,"totalTokenCount":4473}}
                """) };

        if (outcome == "InvalidArguments") draft["stops"]![0]!["latitude"] = 10.123456789m;
        var arguments = new JsonObject { ["payload"] = draft };
        const string question = "Cho mình xin địa chỉ điểm giao cụ thể được không?";
        using var fake = new GeminiReviewProbe { Script = (round, _, _) => round switch
        {
            1 => ReplyTool("search_customers", new() { ["query"] = code, ["purpose"] = "SelectForDraft" }),
            2 => Malformed(),
            3 when outcome == "ProviderFailure" => Malformed(),
            3 when outcome == "UnexpectedFunction" => ReplyTool("prepare_request_draft", arguments),
            3 when outcome == "Question" => GeminiReviewProbe.Reply(GeminiReviewProbe.Say(new JsonObject { ["question"] = question }.ToJsonString())),
            3 => GeminiReviewProbe.Reply(GeminiReviewProbe.Say(arguments.ToJsonString())),
            4 when outcome == "InvalidArguments" => GeminiReviewProbe.Reply(GeminiReviewProbe.Say(arguments.ToJsonString())),
            _ => throw new InvalidOperationException("Unexpected generation.")
        }};
        var service = fixture.Service(db, fake, geocoding: new RecoveryGeocoder(outcome == "GeocodeUnavailable"), testClock: new FixtureClock());
        var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version,
            "Soạn đề xuất 10 bao gạo 1500 kg, lấy tại Chùa Vạn Đức, giao Vincom Thủ Đức ngày 08/12."), None);
        var card = Assert.Single(c.Cards!, item => item.Kind == "CustomerChoice");
        var selection = new AiCardAction(Guid.NewGuid(), "SelectCustomer", customer);
        c = await service.ActOnCardAsync(c.Id, card.Id, selection, None);
        Assert.Null(c.Turns[0].Answer);
        Assert.Equal("Completed", c.Cards!.Single(item => item.Id == card.Id).Status);
        static string[] Names(JsonObject body) => body["tools"]![0]!["functionDeclarations"]!.AsArray()
            .Select(tool => tool!["name"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "geocode_address", "prepare_request_draft", "validate_request_proposal" }, Names(fake.Bodies[1]));
        Assert.Equal(outcome == "InvalidArguments" ? 4 : 3, fake.Bodies.Count);
        var recovery = fake.Bodies[2];
        Assert.False(recovery.ContainsKey("tools"));
        Assert.False(recovery.ContainsKey("toolConfig"));
        var config = recovery["generationConfig"]!;
        Assert.Equal("application/json", config["responseMimeType"]!.GetValue<string>());
        Assert.Equal(4096, config["maxOutputTokens"]!.GetValue<int>());
        var schema = config["responseJsonSchema"]!;
        var stopSchema = schema["properties"]!["payload"]!["properties"]!["stops"]!;
        Assert.NotNull(stopSchema["items"]);
        Assert.Null(stopSchema["maxItems"]);
        Assert.Null(stopSchema["items"]!["properties"]!["clientKey"]!["format"]);
        Assert.Equal("string", schema["properties"]!["question"]!["type"]!.GetValue<string>());
        var history = recovery["contents"]!.ToJsonString();
        Assert.Contains(code, history);
        Assert.Contains("1500", history);
        Assert.DoesNotContain("CANARY", history);
        var turn = c.Turns[^1];
        var details = turn.Details!;
        Assert.Equal(outcome == "InvalidArguments" ? 3 : 2, details.ModelCalls);
        Assert.Equal(outcome == "InvalidArguments" ? 3 : 2, details.HttpAttempts);
        Assert.Equal(0, details.Retries);
        Assert.Equal("MALFORMED_FUNCTION_CALL", details.Attempts[0].ProviderResponse?.FinishReason);
        Assert.Equal("StructuredJson", details.Attempts[1].ProviderResponse?.ResponseMode);
        Assert.Equal(outcome switch { "Prepare" or "GeocodeUnavailable" => 3, "InvalidArguments" => 2, _ => 0 }, details.ToolCalls);
        if (outcome is "Prepare" or "GeocodeUnavailable")
            Assert.Equal(new[] { "geocode_address", "geocode_address", "prepare_request_draft" }, details.Tools!.Select(t => t.Name));
        if (outcome is not ("Prepare" or "GeocodeUnavailable"))
        {
            Assert.Equal(outcome switch
            {
                "ProviderFailure" => "IncompleteModelOutput",
                "UnexpectedFunction" => "InvalidModelOutput",
                _ => null
            }, turn.ErrorCode);
            if (outcome == "Question") Assert.Equal(question, turn.Answer);
            if (outcome == "InvalidArguments")
            {
                var tool = Assert.Single(details.Tools!, t => t.Name == "prepare_request_draft" && t.Outcome == "Failed");
                Assert.Equal("InvalidArguments", tool.Code);
                Assert.Equal("$.payload.stops[0].latitude", tool.ArgumentIssue?.Path);
                Assert.Contains(details.Tools!, t => t.Name == "prepare_request_draft" && t.Outcome == "Skipped" && t.Code == "NoProgress");
            }
            Assert.Null(turn.DraftAction);
            Assert.Null(c.Proposal);
            Assert.DoesNotContain(c.Cards!, item => item.Kind == "DraftConfirmation");
        }
        else
        {
            Assert.Equal("NeedsInformation", turn.DraftAction?.State);
            var stops = c.Proposal!.Payload.Stops;
            Assert.All(stops, stop =>
            {
                Assert.Null(stop.LocationConfirmationToken);
                Assert.Equal(string.Empty, stop.ContactName);
            });
            if (outcome == "Prepare")
            {
                Assert.Contains("Tô Ngọc Vân", stops[0].Address);
                Assert.Contains("216 Võ Văn Ngân", stops[1].Address);
                Assert.Equal(10.123457m, stops[1].Latitude);
                Assert.Equal(106.123457m, stops[1].Longitude);
                var location = c.Cards!.Single(item => item.Kind == "LocationConfirmation" && item.Data.StopKey == stops[1].ClientKey);
                Assert.Equal(stops[1].Address, location.Data.Stop!.Address);
                Assert.Equal(stops[1].Latitude, location.Data.Stop.Latitude);
                Assert.Null(location.Data.Stop.LocationConfirmationToken);
            }
            else
            {
                Assert.Equal("ToolFailed", details.Tools![1].Code);
                Assert.Equal("Chùa Vạn Đức", stops[0].Address);
                Assert.Equal("Vincom Thủ Đức", stops[1].Address);
                Assert.All(stops, stop => { Assert.Null(stop.Latitude); Assert.Null(stop.Longitude); });
            }
            Assert.Equal(customer, c.Proposal.Payload.CustomerId);
            Assert.Contains(c.Cards!, item => item.Kind == "DraftConfirmation" && item.Status == "Pending");
        }
        Assert.False(await db.TransportRequests.AnyAsync(request => request.CustomerId == customer));
        var replay = await service.ActOnCardAsync(c.Id, card.Id, selection, None);
        Assert.Equal(turn.Id, replay.Turns[^1].Id);
        Assert.Equal(outcome == "InvalidArguments" ? 4 : 3, fake.LogicalCalls);
    }

    [Log36PostgreSqlFact]
    public async Task ContactConversationKeepsStopsAndWritesOnlyOnConfirmation()
    {
        const string pickupPhone = "0586000019";
        const string deliveryPhone = "0912000078";
        const string changedPhone = "0912000079";
        await using var db = fixture.Db();
        var customer = await fixture.CustomerAsync();
        var seed = AiPostgreSqlFixture.Payload(customer, 1500);
        var incomplete = AiJson.Read<CreateTransportRequestDraftRequest>(NonContacts(seed));
        var providers = new NoContactLookup();
        using var fake = new GeminiReviewProbe();
        var (service, regularWriter) = fixture.Services(db, fake, new AiPostgreSqlFixture.Actor(fixture.AdminId), providers, providers);
        var c = await service.StartAsync(new(), None);
        c = await service.EditAsync(c.Id, new(0, incomplete), None);
        var old = c.Proposal!;
        var oldCard = Assert.Single(c.Cards!, card => card.Kind == "DraftConfirmation" && card.Status == "Pending");

        async Task SayAsync(string text, Func<System.Net.Http.HttpResponseMessage> reply)
        {
            fake.Script = (_, _, _) => reply();
            c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, text), None);
        }

        await SayAsync("Tiếp tục soạn đề xuất.", () => ReplyTool("prepare_request_draft", new()
        {
            ["payload"] = Logistics.Infrastructure.AiAssistant.Mcp.AiProposalToolInput.ModelPayload(incomplete)
        }));
        var question = c.Turns[^1].Answer!;
        foreach (var point in new[] { "Điểm lấy 1", "Điểm giao 1" })
        {
            Assert.Contains(point + " – Người liên hệ", question);
            Assert.Contains(point + " – Số điện thoại", question);
        }
        var invalid = await Assert.ThrowsAsync<Logistics.Application.Common.Exceptions.ValidationException>(() =>
            regularWriter.CreateDraftAsync(incomplete, None));
        Assert.Equal(invalid.Errors.Keys.Order(), c.Proposal!.Validation.Issues.Select(i => i.Field).Distinct().Order());
        Assert.False(c.Proposal.Validation.CanCreateDraft);

        JsonObject Change(int index, string? name = null, string? phone = null)
        {
            var edit = new JsonObject { ["clientKey"] = c.Proposal!.Payload.Stops[index].ClientKey };
            if (name is not null) edit["contactName"] = name;
            if (phone is not null) edit["contactPhone"] = phone;
            return edit;
        }

        Task PatchAsync(string message, params JsonObject[] updates) => SayAsync(message, () =>
        {
            var p = c.Proposal!;
            return ReplyTool("update_proposal_contacts", new()
            {
                ["proposalId"] = p.Id, ["version"] = p.Version, ["fingerprint"] = p.Fingerprint,
                ["stops"] = new JsonArray(updates.Select(update => update.DeepClone()).ToArray())
            });
        });

        await PatchAsync("Người liên hệ lấy là anh A.", Change(0, name: "anh A"));
        Assert.Equal("anh A", c.Proposal!.Payload.Stops[0].ContactName);
        Assert.DoesNotContain("Điểm lấy 1 – Người liên hệ", c.Turns[^1].Answer);
        Assert.Contains("Điểm giao 1 – Người liên hệ", c.Turns[^1].Answer);
        await PatchAsync("Số điện thoại điểm lấy là 123.", Change(0, phone: "123"));
        Assert.Contains(VietnamContactPhone.Message, c.Turns[^1].Answer);
        Assert.False(c.Proposal!.Validation.CanCreateDraft);
        await PatchAsync($"Tôi muốn chỉnh sửa đề xuất: người liên hệ lấy là anh A sđt là {pickupPhone} và người liên hệ giao là Chị B số đt {deliveryPhone}",
            Change(0, "anh A", pickupPhone), Change(1, "Chị B", deliveryPhone));
        Assert.Equal(pickupPhone, c.Proposal!.Payload.Stops[0].ContactPhone);
        Assert.Equal(deliveryPhone, c.Proposal.Payload.Stops[1].ContactPhone);
        await PatchAsync("Chỉ sửa số điện thoại giao thành +84 912 000 079.", Change(1, phone: "+84 912 000 079"));
        var ready = c.Proposal!;
        Assert.True(ready.Validation.CanCreateDraft);
        Assert.Empty(Logistics.Application.TransportRequests.TransportRequestDraftValidator.Validate(ready.Payload, TimeProvider.System));
        Assert.Equal(pickupPhone, ready.Payload.Stops[0].ContactPhone);
        Assert.Equal("Chị B", ready.Payload.Stops[1].ContactName);
        Assert.Equal(changedPhone, ready.Payload.Stops[1].ContactPhone);
        Assert.Equal(NonContacts(seed), NonContacts(ready.Payload));
        Assert.Equal("Invalidated", c.Cards!.Single(card => card.Id == oldCard.Id).Status);
        Assert.False(await db.TransportRequests.AnyAsync(request => request.CustomerId == customer));
        await Assert.ThrowsAsync<Logistics.Application.Common.Exceptions.ConflictException>(() =>
            service.ConfirmAsync(c.Id, new(Guid.NewGuid(), old.Id, old.Version, old.Fingerprint, oldCard.Id), None));

        var card = Assert.Single(c.Cards!, item => item.Kind == "DraftConfirmation" && item.Status == "Pending");
        var confirm = new AiConfirmDraft(Guid.NewGuid(), ready.Id, ready.Version, ready.Fingerprint, card.Id);
        var receipt = await service.ConfirmAsync(c.Id, confirm, None);
        Assert.Equal(receipt, await service.ConfirmAsync(c.Id, confirm, None));
        c = await service.GetAsync(c.Id, None);
        await SayAsync("Chat thêm sau khi đã lưu.", () => new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"candidates":[{"finishReason":"MAX_TOKENS"}]}""")
        });
        Assert.Equal("IncompleteModelOutput", c.Turns[^1].ErrorCode);
        Assert.Equal(receipt, c.Cards!.Single(item => item.Id == card.Id).Result);
        var saved = await db.TransportRequests.AsNoTracking().SingleAsync(request => request.CustomerId == customer);
        Assert.Equal(receipt.RequestId, saved.Id);
        Assert.Equal(Logistics.Domain.Enums.TransportRequestType.Normal, saved.RequestType);
        Assert.Equal(Logistics.Domain.Enums.TransportRequestStatus.Draft, saved.Status);
        var stops = await db.RequestStops.AsNoTracking().Where(stop => stop.RequestId == saved.Id).OrderBy(stop => stop.SequenceNumber).ToArrayAsync();
        Assert.Equal(("anh A", pickupPhone), (stops[0].ContactName, stops[0].ContactPhone));
        Assert.Equal(("Chị B", changedPhone), (stops[1].ContactName, stops[1].ContactPhone));
        var normalPayload = JsonNode.Parse(AiJson.Write(ready.Payload))!;
        normalPayload["customerId"] = await fixture.CustomerAsync();
        var ordinary = await regularWriter.CreateDraftAsync(AiJson.Read<CreateTransportRequestDraftRequest>(normalPayload.ToJsonString()), None);
        var ordinaryStops = await db.RequestStops.AsNoTracking().Where(stop => stop.RequestId == ordinary.Request.Id)
            .OrderBy(stop => stop.SequenceNumber).ToArrayAsync();
        Assert.Equal(stops.Select(stop => (stop.ContactName, stop.ContactPhone)),
            ordinaryStops.Select(stop => (stop.ContactName, stop.ContactPhone)));
        Assert.Equal(0, providers.Calls);
    }

    [Log36PostgreSqlFact]
    public async Task ContactConversationAsksWhichPickupAndRejectsUnknownStop()
    {
        await using var db = fixture.Db();
        var customer = await fixture.CustomerAsync();
        var seed = JsonNode.Parse(AiJson.Write(AiPostgreSqlFixture.Payload(customer, confirmed: false)))!;
        var second = seed["stops"]![0]!.DeepClone();
        second["clientKey"] = Guid.NewGuid();
        second["sequenceNumber"] = 2;
        second["address"] = "Kho thứ hai của fixture";
        second["contactName"] = "";
        second["contactPhone"] = "";
        seed["stops"]![1]!["sequenceNumber"] = 3;
        seed["stops"]!.AsArray().Insert(1, second);
        const string question = "Bạn muốn sửa liên hệ ở điểm lấy 1 hay điểm lấy 2 tại Kho thứ hai của fixture?";
        using var fake = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Say(question)) };
        var service = fixture.Service(db, fake);
        var c = await service.StartAsync(new(), None);
        c = await service.EditAsync(c.Id, new(0, AiJson.Read<CreateTransportRequestDraftRequest>(seed.ToJsonString())), None);
        var p = c.Proposal!;
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Thêm chị C làm liên hệ điểm lấy."), None);
        Assert.Equal(question, c.Turns[^1].Answer);
        Assert.Equal(p.Fingerprint, c.Proposal!.Fingerprint);
        Assert.Equal(0, c.Turns[^1].Details!.ToolCalls);
        var firstCall = fake.LogicalCalls + 1;
        fake.Script = (round, _, body) =>
        {
            if (round != firstCall)
            {
                Assert.Equal("UnknownProposalStop", ToolResults(body).Single()["error"]!.GetValue<string>());
                return GeminiReviewProbe.Reply(GeminiReviewProbe.Say(question));
            }
            return ReplyTool("update_proposal_contacts", new()
            {
                ["proposalId"] = p.Id, ["version"] = p.Version, ["fingerprint"] = p.Fingerprint,
                ["stops"] = new JsonArray(new JsonObject { ["clientKey"] = Guid.NewGuid(), ["contactName"] = "chị C" })
            });
        };
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Sửa người liên hệ ở kho tiếp theo."), None);
        Assert.Equal("UnknownProposalStop", Assert.Single(c.Turns[^1].Details!.Tools!).Code);
        Assert.Equal(p.Fingerprint, c.Proposal!.Fingerprint);
        Assert.False(await db.TransportRequests.AnyAsync(request => request.CustomerId == customer));
    }

    private static string NonContacts(CreateTransportRequestDraftRequest payload)
    {
        var node = JsonNode.Parse(AiJson.Write(payload))!;
        foreach (var stop in node["stops"]!.AsArray().OfType<JsonObject>())
        {
            stop.Remove("contactName");
            stop.Remove("contactPhone");
        }
        return node.ToJsonString();
    }

    private sealed class NoContactLookup : IGeocodingService, IRoutingService
    {
        internal int Calls { get; private set; }

        public Task<IReadOnlyList<GeocodingResult>> GeocodeAsync(string address, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException("Contact editing does not geocode.");
        }

        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<Logistics.Domain.ValueObjects.GeoCoordinate> coordinates, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException("Contact editing does not calculate routes.");
        }
    }

    private static JsonNode[] ToolResults(JsonObject body) => body["contents"]!.AsArray().Last()!["parts"]!.AsArray()
        .Select(part => part!["functionResponse"]!["response"]!).ToArray();

    private static System.Net.Http.HttpResponseMessage ReplyTool(string name, JsonObject args) =>
        GeminiReviewProbe.Reply(GeminiReviewProbe.Function(name, args));

    private static JsonObject Draft(long customer)
    {
        var payload = AiJson.Read<CreateTransportRequestDraftRequest>(DraftFixture);
        var node = Logistics.Infrastructure.AiAssistant.Mcp.AiProposalToolInput.ModelPayload(payload);
        node["customerId"] = customer;
        return node;
    }

    // Contact information and coordinates are synthetic. No live Photon or Gemini endpoint is called.
    private const string DraftFixture = """
        {
          "sourceType": "Manual",
          "requestedPickupAt": "2026-12-08T08:00:00+07:00",
          "requestedDeliveryAt": "2026-12-08T13:00:00+07:00",
          "stops": [
            {"clientKey":"11111111-1111-4111-8111-111111111111","stopType":"PICKUP","sequenceNumber":1,"handlingProvider":"CUSTOMER",
             "address":"Chùa Vạn Đức, Tam Bình, TP.HCM","contactName":"Liên hệ lấy fixture","contactPhone":"0901234567","latitude":10.77,"longitude":106.69},
            {"clientKey":"22222222-2222-4222-8222-222222222222","stopType":"DELIVERY","sequenceNumber":2,"handlingProvider":"CUSTOMER",
             "address":"Vincom Plaza Thủ Đức, 216 Võ Văn Ngân","contactName":"Liên hệ giao fixture","contactPhone":"0901234568","latitude":10.78,"longitude":106.70}
          ],
          "cargoLots": [
            {"clientKey":"33333333-3333-4333-8333-333333333333","pickupStopKey":"11111111-1111-4111-8111-111111111111",
             "deliveryStopKey":"22222222-2222-4222-8222-222222222222","cargoName":"Gạo","quantity":10,"unit":"bao","weightKg":1500}
          ]
        }
        """;

    private sealed class FixtureClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class RecoveryGeocoder(bool unavailable) : IGeocodingService
    {
        public Task<IReadOnlyList<GeocodingResult>> GeocodeAsync(string address, CancellationToken ct)
        {
            if (unavailable)
                return address == "Chùa Vạn Đức" ? Task.FromResult<IReadOnlyList<GeocodingResult>>([]) :
                    throw new InvalidOperationException("Fixture geocoding failure.");
            return Task.FromResult<IReadOnlyList<GeocodingResult>>(address switch
            {
                "Chùa Vạn Đức" => [new("Chùa Vạn Đức, Tô Ngọc Vân, Tam Bình", new(10.11, 106.11), null, "VN")],
                "Vincom Thủ Đức" => [
                    new("Vincom Plaza Lê Văn Việt, Thành phố Thủ Đức", new(10.12, 106.12), null, "VN"),
                    new("Vincom Plaza Thủ Đức, 216 Võ Văn Ngân", new(10.123456789, 106.123456789), null, "VN")],
                _ => throw new InvalidOperationException("Unexpected geocoding query.")
            });
        }
    }

    private sealed class PrecisionGeocoder : IGeocodingService
    {
        public Task<IReadOnlyList<GeocodingResult>> GeocodeAsync(string address, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<GeocodingResult>>([new(address, new(10.123456789, 106.789123456), "Fixture", "VN")]);
    }
}
