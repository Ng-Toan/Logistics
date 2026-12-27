using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.TransportRequests;
using Logistics.Application.Trips;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.Trips;
using Logistics.Infrastructure.Staff;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.Infrastructure.AiAssistant;

internal sealed partial class AiAssistantService
{
    private sealed record RequestSource(long Id, string Code, long Version);

    private IQueryable<TransportRequest> VisibleRequests() => db.TransportRequests.Active().ForStaff(actor).AsNoTracking();

    private static string? RequestCodeArgument(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty("requestCode", out var code) &&
        code.ValueKind == JsonValueKind.String && code.GetString()?.Trim() is { Length: >= 1 and <= 100 } text
            ? text : null;

    private async Task<RequestSource[]> RequestSourcesAsync(AiConversation conversation, string? code, CancellationToken ct)
    {
        var visible = VisibleRequests();
        var folded = code?.ToUpperInvariant();
        var matches = await (code is null ? visible.Where(r => r.Id == conversation.RequestId) : visible.Where(r => r.RequestCode.ToUpper() == folded))
            .OrderByDescending(r => r.RequestCode == code).ThenBy(r => r.Id).Take(2)
            .Select(r => new RequestSource(r.Id, r.RequestCode, r.RowVersion)).ToArrayAsync(ct);
        return code is not null && matches.FirstOrDefault()?.Code == code ? [matches[0]] : matches;
    }

    private static JsonElement MissingRequest(RequestSource[] matches) => matches.Length > 1
        ? AiJson.Element(new { error = "AmbiguousRequestCode", guidance = "Hỏi Admin làm rõ mã hồ sơ trước khi tiếp tục." })
        : AiJson.Element(new { error = "RequestNotFound", guidance = "Không tìm thấy đúng mã hồ sơ. Kiểm tra lại mã và không chọn hồ sơ gần giống." });

    private async Task<object> RequestContextAsync(long id, CancellationToken ct) => RequestContext(await requests.GetByIdAsync(id, ct));

    internal static object RequestContext(TransportRequestDetailResponse r)
    {
        var customer = new { r.Request.CustomerName, r.CustomerIsActive, r.CustomerIsEmailVerified };
        return new { request = new { r.Request.Id, r.Request.RequestCode, r.Request.Status, r.Request.RowVersion, r.Request.RequestType },
            customer, r.RequestedPickupAt, r.RequestedDeliveryAt, r.ReviewWarnings,fulfillment=r.Request.Fulfillment,
            stops = r.Stops.Select(s => new { s.Id, s.StopType, s.SequenceNumber, s.Address, s.Latitude, s.Longitude, s.LocationConfirmedAt,
                s.HandlingProvider, HasContactName = !string.IsNullOrWhiteSpace(s.ContactName), HasContactPhone = !string.IsNullOrWhiteSpace(s.ContactPhone) }),
            lots = r.CargoLots.Select(l => new { l.Id, l.CargoName, l.Unit, l.Quantity, l.WeightKg, l.PickupStopId, l.DeliveryStopId }) };
    }
    private static JsonObject ModelPayload(CreateTransportRequestDraftRequest payload) => Mcp.AiProposalToolInput.ModelPayload(payload);

    private sealed record DraftCard(Guid Id, string Kind, string Status);
    private Task<DraftCard[]> DraftCardsAsync(Guid conversation, Guid proposal, long version, string fingerprint, CancellationToken ct) =>
        db.Set<AiConversationCard>().AsNoTracking().Where(k => k.ConversationId == conversation &&
            k.ProposalId == proposal && k.ProposalVersion == version && k.Fingerprint == fingerprint &&
            (k.Status == "Pending" || k.Status == "Deferred") &&
            (k.Kind == "DraftConfirmation" || k.Kind == "LocationConfirmation"))
            .Select(k => new DraftCard(k.Id, k.Kind, k.Status)).ToArrayAsync(ct);

    private static string? DraftInteraction(IEnumerable<DraftCard> cards, bool canCreate)
    {
        if (!canCreate) return null;
        if (cards.Any(k => k.Kind == "LocationConfirmation" && k.Status == "Pending")) return "AwaitingLocation";
        return cards.Any(k => k.Kind == "DraftConfirmation" && k.Status == "Pending") ? "AwaitingConfirmation" : null;
    }
    private async Task<JsonElement> ToolAsync(AiConversation c, Guid lease, string name, JsonElement args, CancellationToken ct)
    {
        switch (name)
        {
            case "preview_handling_price":
                return await PreviewHandlingAsync(c,args,ct);
            case "analyze_transport":
                return await AnalyzeTransportAsync(c, lease, args, ct);
            case "search_customers":
                return await SearchCustomersAsync(c, lease, args, ct);
            case "get_request_context":
                var code = RequestCodeArgument(args);
                if (code is null && c.RequestId is null)
                    return AiJson.Element(new { error = "NoRequestContext", guidance = "Công cụ này chỉ đọc yêu cầu đã lưu. Nếu Admin đang nói về đề xuất chưa lưu, dùng analyze_transport source Proposal; không đòi mã yêu cầu của proposal." });
                var matches = await RequestSourcesAsync(c, code, ct);
                if (matches.Length != 1) return MissingRequest(matches);
                var detail = await requests.GetByIdAsync(matches[0].Id, ct);
                if (detail.Request.RequestCode != matches[0].Code)
                    throw new ConflictException("Mã yêu cầu đã đổi trong lúc tra cứu.");
                return AiJson.Element(RequestContext(detail));
            case "validate_request_proposal":
                var validationSource = await db.Set<AiProposal>().AsNoTracking().SingleOrDefaultAsync(p => p.ConversationId == c.Id, ct);
                return AiJson.Element(await ValidateAsync(Mcp.AiProposalReferences.Read(args, c.Id,
                    validationSource is null ? null : AiJson.Read<CreateTransportRequestDraftRequest>(validationSource.Payload)), ct));
            case "prepare_request_draft":
                if (c.RequestId is not null) return AiJson.Element(new { error = "ReadOnlyContext", guidance = "Mở cuộc trao đổi tạo mới để soạn yêu cầu mới." });
                var currentContext = await OwnedAsync(c.Id, ct);
                var previous = await db.Set<AiProposal>().AsNoTracking().SingleOrDefaultAsync(p => p.ConversationId == c.Id, ct);
                if (previous?.Status == "Created")
                    return AiJson.Element(new { error = "ProposalAlreadyCreated", guidance = "Mở cuộc trao đổi mới nếu cần soạn đề xuất khác." });
                var pendingChoices = await db.Set<AiConversationCard>().AsNoTracking().Where(k => k.ConversationId == c.Id && k.Kind == "CustomerChoice" && k.Status == "Pending").ToArrayAsync(ct);
                if (pendingChoices.Any(k => k.ProposalVersion == previous?.Version && AiJson.Read<AiCardPayload>(k.Payload).Purpose == "Draft"))
                    return AiJson.Element(new { error = "CustomerSelectionRequired", interaction = new { state = "AwaitingCustomer" } });
                var previousPayload = previous is null ? null : AiJson.Read<CreateTransportRequestDraftRequest>(previous.Payload);
                var payload = Mcp.AiProposalReferences.Read(args, c.Id, previousPayload);
                var retainedCustomer = currentContext.SelectedCustomerId ?? previousPayload?.CustomerId;
                if (retainedCustomer is null && AiWorkflow.Read(currentContext.Workflow).ViewedCustomerId.HasValue && payload.CustomerId is { } candidateId)
                {
                    var candidateCode = await db.Customers.AsNoTracking().Where(x => x.Id == candidateId).Select(x => x.CustomerCode).SingleOrDefaultAsync(ct);
                    if (candidateCode is not null)
                        return await SearchCustomersAsync(currentContext, lease, AiJson.Element(new { query = candidateCode, purpose = "SelectForDraft" }), ct);
                }
                if (retainedCustomer is { } selected && payload.CustomerId != selected)
                    return AiJson.Element(new { error = "SelectedCustomerMismatch", guidance = "Giữ đúng khách Admin đã chọn; muốn đổi khách hãy tìm và để Admin chọn lại." });
                if (previousPayload is { } oldPayload)
                {
                    if (oldPayload.Stops.Any(s => !payload.Stops.Any(x => x.ClientKey == s.ClientKey)) ||
                        oldPayload.CargoLots.Any(l => !payload.CargoLots.Any(x => x.ClientKey == l.ClientKey)))
                        return AiJson.Element(new { error = "RowsRequireReview", guidance = "Không bỏ dòng đang soạn. Admin có thể xóa dòng rõ ràng trong Xem và sửa." });
                    payload = KeepReceipts(payload, oldPayload);
                }
                AiProposalResponse prepared;
                try { prepared = await SaveProposalAsync(c.Id, payload, null, lease, ct); }
                catch (Exception e) when (e is DbUpdateException or NpgsqlException)
                {
                    db.ChangeTracker.Clear();
                    return AiJson.Element(new { error = "ProposalPersistenceFailed",
                        guidance = "Chưa xác định được kết quả lưu đề xuất. Đọc lại hội thoại trước khi thao tác tiếp." });
                }
                return await ProposalToolResultAsync(c.Id, prepared, ct);
            case "update_proposal_contacts":
                return await UpdateProposalContactsAsync(c, lease, args, ct);
            case "present_request_result":
                return await PresentDraftAsync(c, args, ct);
            case "preview_transport_plan":
                return await PreviewScenarioToolAsync(c, lease, Mcp.AiToolCatalog.ReadPreview(args), RequestCodeArgument(args), ct);
            case "create_request_draft":

                var snapshot = await db.Set<AiProposal>().AsNoTracking().SingleOrDefaultAsync(p => p.ConversationId == c.Id, ct);
                if (snapshot is null)
                    return AiJson.Element(new { error = "ProposalNotPrepared", guidance = "Chưa có thẻ đề xuất. Hãy chuẩn bị từ dữ kiện đã có hoặc hỏi đúng phần còn thiếu." });
                if (snapshot.Id != args.GetProperty("proposalId").GetGuid() || snapshot.Version != args.GetProperty("version").GetInt64())
                    return AiJson.Element(new { error = "ProposalReferenceChanged", guidance = "Dùng phiên bản đề xuất hiện hành trong ngữ cảnh. Không hướng dẫn xác nhận phiên bản cũ." });
                return AiJson.Element(new { error = "AdminConfirmationRequired",
                    guidance = "Dùng present_request_result với đúng tham chiếu để kiểm tra thẻ hoặc kết quả. Chat không tạo yêu cầu." });
            case "geocode_address":
                var candidates = await geocoding.GeocodeAsync(args.GetProperty("address").GetString()!, ct);
                return AiJson.Element(new
                {
                    candidates = candidates.Take(5).Select(candidate => candidate with
                    {
                        // Proposal coordinates use numeric scale 6. These remain search suggestions.
                        Coordinate = new(Math.Round(candidate.Coordinate.Latitude, 6, MidpointRounding.AwayFromZero),
                            Math.Round(candidate.Coordinate.Longitude, 6, MidpointRounding.AwayFromZero))
                    }),
                    locationConfirmed = false,
                    guidance = "Chỉ là ứng viên chưa xác nhận; geocode chưa tạo đề xuất hay thẻ bản đồ. " +
                        "Nếu Admin đang soạn, tiếp tục bằng prepare_request_draft từ dữ kiện đã biết để backend phát lựa chọn/thẻ thực. " +
                        "Nếu chỉ tra cứu, trả kết quả tra cứu, không chuyển thành soạn. Không bảo Admin bấm/chọn thẻ chưa có."
                });
            default: return AiJson.Element(new { error = "UnknownTool" });
        }
    }
    private async Task<JsonElement> PreviewScenarioToolAsync(AiConversation c, Guid lease, AiPlanPreviewInput input,
        string? requestCode, CancellationToken ct)
    {
        AiTimePlan preview;
        try
        {
            var reference = await FindReferencedPlanAsync(c.Id, input.ScenarioId, ct);
            if (requestCode is null && reference?.SourceType == "Request")
                requestCode = reference.SourceRequestCode;
            RequestSource? request = null;
            if (requestCode is not null || c.RequestId.HasValue)
            {
                var sources = await RequestSourcesAsync(c, requestCode, ct);
                if (sources.Length != 1) return reference is null ? MissingRequest(sources) : ScenarioReferenceUnavailable();
                request = sources[0];
            }
            preview = await PreviewScenarioAsync(c, lease, input, request, reference, ct);
        }
        catch (Exception error) when (input.ScenarioId.HasValue && error is (ConflictException or NotFoundException))
        {
            return ScenarioReferenceUnavailable();
        }
        var assessment = ModelPlanAssessment(preview.Assessment)!;
        if (!input.SuggestOrder && !input.CheckDrivers && !input.AreaOnly && !input.ScenarioId.HasValue &&
            assessment.AreaSummary!.PointsOmitted == 0)
            return AiJson.Element(preview with { Baseline = preview.Baseline with { Stops = [], Legs = [] }, Assessment = assessment });

        // Keep full manifests and driver assessments on the card.
        return AiJson.Element(preview with
        {
            Baseline = preview.Baseline with { Stops = [], Legs = [] },
            Plan = preview.Plan with { Stops = [], Legs = [] },
            Assessment = assessment with
            {
                Drivers = assessment.Drivers.OrderBy(driver => driver.Outcome == "Eligible" ? 0 :
                        driver.Outcome == "InsufficientData" ? 1 : 2).Take(5)
                    .Select(driver => driver with { Reasons = driver.Reasons.Take(3).ToArray() }).ToArray()
            }
        });
    }

    private static JsonElement ScenarioReferenceUnavailable() => AiJson.Element(new
    {
        error = "ScenarioReferenceUnavailable",
        guidance = "Chọn phương án còn hiệu lực của đúng hồ sơ trong cuộc trò chuyện này. Để thử giờ, phương án cần có chặng tuyến đã xác minh và mốc giờ thử hợp lệ."
    });

    private const int ModelPlanPointLimit = 12;
    private const int ModelPlanAddressLimit = 80;

    private static AiPlanAssessment? ModelPlanAssessment(AiPlanAssessment? assessment)
    {
        if (assessment is null) return null;
        var sample = assessment.Points.Take(ModelPlanPointLimit).ToArray();
        var points = sample.Select(point => point.Address.Length <= ModelPlanAddressLimit ? point :
            point with { Address = string.Concat(point.Address.EnumerateRunes().Take(ModelPlanAddressLimit)) + "…" }).ToArray();
        var summary = assessment.SummarizeArea(points.Length);
        if (summary.DetailGuidance is null && sample.Any(point => point.Address.Length > ModelPlanAddressLimit))
            summary = summary with { DetailGuidance = "Địa chỉ trong points đã rút gọn. Thẻ phương án hiển thị địa chỉ đầy đủ." };
        return assessment with { Points = points, AreaSummary = summary,
            Drivers = assessment.Drivers.Select(driver => driver with { CandidatePlan = null, ChainBasis = null }).ToArray() };
    }

    private async Task<JsonElement> UpdateProposalContactsAsync(AiConversation conversation, Guid lease, JsonElement args, CancellationToken ct)
    {
        if (conversation.RequestId is not null)
            return AiJson.Element(new { error = "ReadOnlyContext" });
        var current = await db.Set<AiProposal>().AsNoTracking().SingleOrDefaultAsync(p => p.ConversationId == conversation.Id, ct);
        if (current is null) return AiJson.Element(new { error = "ProposalNotPrepared" });
        if (current.Status == "Created")
            return AiJson.Element(new { error = "ProposalAlreadyCreated", guidance = "Mở yêu cầu nháp từ thẻ biên nhận để sửa trong màn quản lý." });
        if (current.Id != args.GetProperty("proposalId").GetGuid() || current.Version != args.GetProperty("version").GetInt64() ||
            current.Fingerprint != args.GetProperty("fingerprint").GetString())
            return AiJson.Element(new { error = "ProposalReferenceChanged", guidance = "Dùng phiên bản đề xuất hiện hành." });

        var root = JsonNode.Parse(current.Payload)!.AsObject();
        var stops = root["stops"]!.AsArray().OfType<JsonObject>().ToLookup(stop => stop["clientKey"]!.GetValue<Guid>());
        foreach (var edit in args.GetProperty("stops").EnumerateArray())
        {
            var matches = stops[edit.GetProperty("clientKey").GetGuid()].Take(2).ToArray();
            if (matches.Length != 1)
                return AiJson.Element(new { error = "UnknownProposalStop", guidance = "Dùng clientKey đúng điểm hoặc hỏi Admin nếu chưa phân biệt được." });
            var stop = matches[0];
            if (edit.TryGetProperty("handlingProvider", out var provider)) stop["handlingProvider"] = provider.GetString();
            if (edit.TryGetProperty("contactName", out var name)) stop["contactName"] = name.GetString();
            if (edit.TryGetProperty("contactPhone", out var phone)) stop["contactPhone"] = phone.GetString();
        }
        var payload = AiJson.Read<CreateTransportRequestDraftRequest>(root.ToJsonString());
        var prepared = await SaveProposalAsync(conversation.Id, payload, current.Version, lease, ct);
        return await ProposalToolResultAsync(conversation.Id, prepared, ct);
    }

    private async Task<JsonElement> ProposalToolResultAsync(Guid conversationId, AiProposalResponse prepared, CancellationToken ct)
    {
        var cards = await DraftCardsAsync(conversationId, prepared.Id, prepared.Version, prepared.Fingerprint, ct);
        var state = DraftInteraction(cards, prepared.Validation.CanCreateDraft);
        var card = cards.SingleOrDefault(k => k.Kind == "DraftConfirmation" && k.Status == "Pending");
        var action = card is null ? null : new AiVerifiedDraftAction(state ?? "NeedsInformation",
            prepared.Id, prepared.Version, prepared.Fingerprint, card.Id);
        var question = AiDraftIssuePresentation.InformationQuestion(prepared);
        if (action is not null && (state is not null || question is not null))
            return AiJson.Element(new
            {
                proposal = new { prepared.Id, prepared.Version, prepared.Fingerprint },
                cards, draftAction = action, interaction = new { state = state ?? "NeedsInformation", question }
            });
        return AiJson.Element(new
        {
            proposal = new { prepared.Id, prepared.Version, prepared.Fingerprint, payload = ModelPayload(prepared.Payload),
                prepared.Validation, prepared.Status },
            cards, draftAction = action
        });
    }

    private async Task<AiProposalValidation> ValidateAsync(CreateTransportRequestDraftRequest input, CancellationToken ct)
    {
        CheckPayload(input);
        var issues = TransportRequestDraftValidator.Validate(input, clock)
            .SelectMany(e => e.Value.Select(m => new AiValidationIssue(e.Key,
                m.Contains("Vui lòng", StringComparison.OrdinalIgnoreCase) || m.Contains("thiếu", StringComparison.OrdinalIgnoreCase)
                    || m.Contains("chưa có", StringComparison.OrdinalIgnoreCase) ? "Missing" : "Invalid", m))).ToList();
        if (input.CargoLots.All(l => l.WeightKg.HasValue))
        {
            try { TransportRequests.TransportRequestWriteService.CalculateTotalWeight(input.CargoLots); }
            catch (ValidationException error)
            { issues.AddRange(error.Errors.SelectMany(e => e.Value.Select(m => new AiValidationIssue(e.Key, "Invalid", m)))); }
        }
        AiCustomerOption? customer = null;
        if (input.CustomerId is { } id)
        {
            var c = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
            if (c is not null) customer = new(c.Id, c.CustomerCode, c.CustomerName, c.Type.ToString(), c.IsActive && c.EmailVerifiedAt != null);
            try { await customers.EnsureEligibleForRequestAsync(id, ct); }
            catch (Exception ex) when (ex is BadRequestException or NotFoundException or ConflictException)
            { issues.Add(new("CustomerId", "Invalid", "Khách không tồn tại, ngừng hoạt động hoặc chưa xác minh email.")); }
        }
        var warnings = new List<string> { "Tạo nháp không phải duyệt yêu cầu hoặc xác nhận khách đã đồng ý; chưa đặt lịch/xe/tài xế." };
        for (var i = 0; i < input.Stops.Count; i++)
        {
            var s = input.Stops[i];
            if (!string.IsNullOrEmpty(s.LocationConfirmationToken)) locations.Validate(s);
            else warnings.Add($"Điểm {i + 1} chưa xác nhận trên bản đồ; chưa đủ gửi duyệt/tính tuyến.");
        }
        if (!input.RequestedDeliveryAt.HasValue) warnings.Add("Chưa có giờ giao mong muốn để đối chiếu; không coi khách linh hoạt.");
        // Submission uses the same production validator on an unsaved graph.
        var graph = ProposalGraph.Create(input, locations);
        var submission = issues.Count == 0 && TransportRequestSubmissionValidator.Validate(graph).Count == 0;
        return new(issues.Count == 0 && customer?.Eligible == true, submission, issues, warnings, customer);
    }
    private static void CheckPayload(CreateTransportRequestDraftRequest p)
    {
        if (p.SourceType != "Manual" || p.Stops is null || p.CargoLots is null || p.Stops.Count > 30 || p.CargoLots.Count > 100 ||
            p.Stops.Any(s => s is null || s.Id is not null || s.WindowStartAt is not null || s.WindowEndAt is not null) ||
            p.CargoLots.Any(l => l is null || l.Id is not null) || AiJson.Write(p).Length > 30000)
            throw new BadRequestException("Đề xuất phải là Manual, không có ID đã lưu/khung giờ từng điểm, tối đa 30 điểm và 100 lô/30.000 ký tự.");
    }
    private async Task<AiProposal?> ProposalForUpdateAsync(Guid id, CancellationToken ct)
    {
        var local = db.Set<AiProposal>().Local.SingleOrDefault(p => p.ConversationId == id);
        if (local is not null) db.Entry(local).State = EntityState.Detached;
        return await db.Set<AiProposal>().SingleOrDefaultAsync(p => p.ConversationId == id, ct);
    }
    public async Task<AiConversationResponse> EditAsync(Guid id, AiEditProposal input, CancellationToken ct)
    {
        var c = await OwnedAsync(id, ct);
        if (c.RequestId is not null) throw new BadRequestException("Ngữ cảnh yêu cầu hiện có chỉ hỗ trợ phân tích.");
        await SaveProposalAsync(id, input.Payload, input.Version, null, ct);
        return await GetAsync(id, ct);
    }
    private async Task<AiProposalResponse> SaveProposalAsync(Guid id, CreateTransportRequestDraftRequest input,
        long? expected, Guid? lease, CancellationToken ct)
    {
        var validation = await ValidateAsync(input, ct);
        AiProposal? savedProposal = null;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var c = await LockAsync(id, ct);
            if (c.RequestId is not null) throw new BadRequestException("Ngữ cảnh chỉ đọc.");
            if (lease is { } l) await RequireLeaseAsync(id, l, ct); else RequireIdle(c);
            var p = await ProposalForUpdateAsync(id, ct);
            if (p?.Status == "Created") throw new ConflictException("Đề xuất đã tạo yêu cầu; bắt đầu cuộc trao đổi mới.");
            if (expected.HasValue && (p?.Version ?? 0) != expected) throw new ConflictException("Phiên bản đề xuất đã đổi.");
            if (p is not null) input = KeepLegacyVolumes(input, AiJson.Read<CreateTransportRequestDraftRequest>(p.Payload));
            if (p is null) { p = new() { Id = Guid.NewGuid(), ConversationId = id }; db.Add(p); }
            var changed = ApplyProposal(p, input, validation);
            if (lease is null)
            {
                c.SelectedCustomerId = validation.Customer?.Eligible == true ? input.CustomerId : null;
                var choices = await db.Set<AiConversationCard>().Where(k => k.ConversationId == id && k.Kind == "CustomerChoice" && k.Status == "Pending").ToArrayAsync(ct);
                foreach (var choice in choices) { choice.Status = "Invalidated"; choice.UpdatedAt = clock.GetUtcNow(); }
            }
            if (changed || !(await DraftCardsAsync(c.Id, p.Id, p.Version, p.Fingerprint, ct)).Any(k => k.Kind == "DraftConfirmation"))
            {
                await AddProposalCardsAsync(c, p, lease, ct);
                c.Version++;
                c.UpdatedAt = clock.GetUtcNow();
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            savedProposal = p;
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
        return Response(savedProposal)!;
    }
    private static CreateTransportRequestDraftRequest KeepReceipts(CreateTransportRequestDraftRequest input, CreateTransportRequestDraftRequest previous)
    {
        var node = JsonSerializer.SerializeToNode(input, AiJson.Options)!.AsObject();
        for (var i = 0; i < input.Stops.Count; i++)
        {
            var s = input.Stops[i];
            var old = previous.Stops.SingleOrDefault(x => x.ClientKey == s.ClientKey);
            if (old is not null && old.Address == s.Address && old.Latitude == s.Latitude && old.Longitude == s.Longitude &&
                old.StopType == s.StopType && old.SequenceNumber == s.SequenceNumber)
                node["stops"]![i]!["locationConfirmationToken"] = old.LocationConfirmationToken;
        }
        return KeepLegacyVolumes(AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString()), previous);
    }
    private static CreateTransportRequestDraftRequest KeepLegacyVolumes(CreateTransportRequestDraftRequest input, CreateTransportRequestDraftRequest previous)
    {
        var node = JsonSerializer.SerializeToNode(input, AiJson.Options)!.AsObject();
        foreach (var lot in node["cargoLots"]!.AsArray().OfType<JsonObject>())
        {
            var key = lot["clientKey"]!.GetValue<Guid>();
            var old = previous.CargoLots.SingleOrDefault(item => item.ClientKey == key);
            // Retain archive values, never collect/modify them from model input.
            lot["volumeM3"] = old?.VolumeM3;
        }
        return AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString());
    }
}
