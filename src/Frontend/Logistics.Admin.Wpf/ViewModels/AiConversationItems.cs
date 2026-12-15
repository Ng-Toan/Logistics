using System.Globalization;
using Logistics.Admin.Wpf.Commands;
using Logistics.Contracts.AiAssistant;

namespace Logistics.Admin.Wpf.ViewModels;

public abstract record AiConversationItem(string Key);
public sealed record AiMessageItem(string Key, string Role, string Text, string Delivery = "Sent") : AiConversationItem(Key)
{
    public bool IsAdmin => Role == "User";
    public string Avatar => IsAdmin ? "B" : "✦";
    public string Author => IsAdmin ? "Bạn" : "Trợ lý Logistics";
    public string DeliveryLabel => Delivery switch { "Sending" => "Đang gửi…", "Failed" => "Chưa gửi được", _ => "" };
}
public sealed record AiProgressItem(string Key, string Text) : AiConversationItem(Key);
public sealed record AiTurnInfoItem(string Key, string Text) : AiConversationItem(Key)
{
    public static AiTurnInfoItem Create(AiTurnDetails details)
    {
        var state = details.StopReason switch { "AwaitingCustomer" => "Chờ chọn khách", "AwaitingLocation" => "Chờ xác nhận vị trí",
            "AwaitingConfirmation" => "Chờ xác nhận tạo nháp", "AwaitingInformation" => "Chờ bổ sung thông tin",
            "UnverifiedProposalReply" => "Chưa có bằng chứng tạo đề xuất", "Completed" => "Hoàn tất", _ => details.StopReason };
        var wait = details.RetryAfterSeconds is { } seconds ? $"\nGemini thông báo có thể thử lại sau {seconds:0.#} giây kể từ phản hồi." : "";
        return new("details:" + details.TurnId, $"Lượt: {details.TurnId}\nNguồn: {details.Source}\n" +
            $"Model: {details.ModelCalls} lần · HTTP: {(details.Source == "Legacy" ? "chưa được đo" : details.HttpAttempts.ToString())} · Gửi lại HTTP: {details.Retries}\n" +
            $"Công cụ: {details.ToolCalls} · Kết thúc: {state}\nToken provider{(details.UsageComplete ? "" : " (có thể chưa đủ)")}: vào {details.InputTokens?.ToString() ?? "chưa có"}, ra {details.OutputTokens?.ToString() ?? "chưa có"}" + wait +
            string.Concat(details.Attempts.Select(AttemptText)) +
            string.Concat((details.Tools ?? []).Select(t => $"\nCông cụ {t.Ordinal?.ToString() ?? "—"}: {t.Name} · {t.Code ?? t.Outcome} · {t.DurationMs} ms" +
                (t.ArgumentIssue is { } issue ? $"\n{issue.Path} · {issue.Kind} · {issue.Expected}" : "") +
                (t.RoutingCalls is { } routing ? $"\nProvider tuyến {routing} · Ma trận {t.MatrixCalls ?? 0}" : ""))));
    }

    private static string AttemptText(AiAttemptDetails attempt)
    {
        var heading = $"\nModel {attempt.CallOrdinal}, HTTP {attempt.AttemptOrdinal}: {attempt.HttpStatus?.ToString() ?? "—"}" +
            $" · {attempt.Code ?? attempt.Outcome} · {attempt.DurationMs} ms";
        if (attempt.ProviderResponse is not { } diagnostic) return heading;
        static string Number(int? number) => number?.ToString(CultureInfo.InvariantCulture) ?? "—";
        var mode = diagnostic.ResponseMode == "StructuredJson" ? " (JSON có cấu trúc)" : "";
        return heading + $"\n  Gemini{mode}: {diagnostic.Category} · finishReason {diagnostic.FinishReason ?? "—"}" +
            $" · promptBlock {diagnostic.PromptBlockReason ?? "—"} · finishMessage {(diagnostic.HasFinishMessage == true ? "có" : "—")}" +
            $"\n  Candidate {Number(diagnostic.CandidateIndex)} / {Number(diagnostic.CandidateCount)} · {Number(attempt.ResponseBytes)} byte" +
            $" · parts {Number(diagnostic.PartCount)} · function calls {Number(diagnostic.FunctionCallCount)} · signatures {Number(diagnostic.ThoughtSignatureCount)}" +
            $"\n  Token lần gọi: vào {Number(attempt.InputTokens)}, ra {Number(attempt.OutputTokens)}, tổng {Number(attempt.TotalTokens)}" +
            $", thinking {Number(attempt.ThoughtTokens)}, cache {Number(attempt.CachedTokens)} · maxOutputTokens {diagnostic.MaxOutputTokens}" +
            (diagnostic.FinishMessageToolHint is { } hint ? $"\n  Provider nhắc tool {hint} (gợi ý, chưa phải lời gọi đã thực thi)." : "") +
            (diagnostic.Request is { } request ? RequestText(request) : "");
    }
    private static string RequestText(AiProviderRequestDetails request)
    {
        static string Short(string text) => text[..Math.Min(12, text.Length)];
        static string Yes(bool value) => value ? "có" : "không";
        return $"\n  {request.Version} · build {Short(request.RuntimeBuild)} · bước {request.Stage}" +
            $"\n  Schema {Short(request.SchemaFingerprint)} · {request.Tools.Count} tool: {string.Join(", ", request.Tools)}" +
            $"\n  Context {request.MessageCount} tin · call/response {request.FunctionCalls}/{request.FunctionResponses}" +
            $" · response thiếu call {request.ResponsesWithoutCall} · call thiếu response {request.CallsWithoutResponse}" +
            $" · thought parts {request.ThoughtParts} · signed parts {request.SignedParts}" +
            (request.Context is { } state ? $"\n  Khách đã chọn: {Yes(state.SelectedCustomer)} · Proposal Prepared: {Yes(state.PreparedProposal)}" +
                $" · Hồ sơ đã lưu: {Yes(state.ExistingRequest)} · Tiếp tục sau chọn khách: {Yes(state.DraftContinuation)}" : "");
    }
}
public sealed record AiErrorItem(string Key, string Text, string Code, string ActionLabel, AsyncRelayCommand? Action) : AiConversationItem(Key);
public sealed record AiInteractionItem(string Key, AiCardViewModel Card) : AiConversationItem(Key);
public sealed record AiPlanReferenceItem(string Key, AsyncRelayCommand Open) : AiConversationItem(Key);

public sealed class AiCustomerChoice(AiCustomerOption value, AsyncRelayCommand command, bool selected = false)
{
    public long Id => value.Id;
    public string Name => value.Name;
    public string Detail => $"{(selected ? "Đã chọn · " : "")}{value.Code} · {value.Type} · {(value.Eligible ? "Đủ điều kiện" : "Chưa đủ điều kiện tạo yêu cầu")}";
    public AsyncRelayCommand Select { get; } = command;
}

public sealed class AiCardViewModel(AiCardResponse value, AiAssistantViewModel owner)
{
    public AiCardResponse Value => value;
    public string Kind => value.Kind;
    public string Status => value.Status;
    public string StatusLabel => value.Status switch { "Deferred" => "Để sau", "Invalidated" => "Đã hết hiệu lực", "Completed" => value.Kind switch
        { "CustomerChoice" => "Đã chọn", "LocationConfirmation" => "Đã xác nhận", "TransportPlan" => value.Data.Plan?.Assessment?.OptimizationOutcome == "Incomplete" ? "Chưa tối ưu" : value.Data.Plan?.Plan.Outcome == "Calculated" ? "Đã tính" : "Thiếu dữ kiện", _ => "Đã tạo nháp" }, _ => "Chờ bạn" };
    public string CustomerPrompt => value.Data.Purpose == "Lookup" ? "Chọn khách cần xem thông tin. Thao tác này không đổi khách của đề xuất."
        : value.SelectedCustomerId.HasValue ? "Lựa chọn đã được ghi nhận trong cuộc trao đổi." : "Chọn mã khách cho đề xuất để tiếp tục.";
    public string Title => value.Kind switch
    {
        "CustomerChoice" => value.Data.Purpose == "Lookup" ? "Làm rõ khách cần tra cứu" : value.SelectedCustomerId.HasValue ? "Đã chọn khách hàng" : "Chọn đúng khách hàng",
        "LocationConfirmation" => "Xác nhận " + StopLabel,
        "DraftConfirmation" => value.Result is { } result ? "Đã tạo yêu cầu nháp " + result.RequestCode
            : "Xem trước yêu cầu vận chuyển",
        "TransportPlan" => new AiTimePlanCard(value.Data.Plan!, 1).Title,
        _ => "Kết quả"
    };
    public string StopLabel => Stop is { } s ? $"{(s.StopType == "PICKUP" ? "điểm lấy" : "điểm giao")} {s.SequenceNumber}" : "vị trí";
    public Logistics.Contracts.TransportRequests.RequestStopInput? Stop => value.Data.Stop ?? value.Data.Proposal?.Payload.Stops.SingleOrDefault(s => s.ClientKey == value.Data.StopKey);
    public string LocationText => $"{Stop?.Address ?? "Chưa có địa chỉ"}\n{Stop?.ContactName} · {Stop?.ContactPhone}\n" +
        (value.Status == "Completed" ? "Vị trí đã được xác nhận trong cuộc trao đổi." : "Chọn và xác nhận vị trí trên bản đồ để tính tuyến.");
    public string ProposalSummary => value.Data.Proposal is { } p ?
        $"{p.Validation.Customer?.Code ?? "Chưa chọn khách"} · {p.Validation.Customer?.Name}\n" +
        $"{p.Payload.Stops.Count} điểm · {p.Payload.CargoLots.Count} lô · Phiên bản {p.Version}\nChỉ tạo bản nháp, chưa gửi duyệt." : "";
    public AiDraftPreviewCard? DraftPreview => value.Data.Proposal is { } p ? new(p) : null;
    public string ProposalDetails
    {
        get
        {
            if (value.Data.Proposal is not { } p) return "";
            string Point(Guid key) => p.Payload.Stops.SingleOrDefault(s => s.ClientKey == key) is { } s ?
                $"{(s.StopType == "PICKUP" ? "Lấy" : "Giao")} {s.SequenceNumber}" : "Chưa liên kết";
            return $"Giờ lấy: {Time(p.Payload.RequestedPickupAt)}\nGiờ giao mong muốn: {Time(p.Payload.RequestedDeliveryAt)}\n\n" +
                string.Join("\n\n", p.Payload.Stops.Select(s => $"{Point(s.ClientKey)} · {s.Address}\nLiên hệ: {s.ContactName} · {s.ContactPhone}\nBốc/dỡ: {Logistics.Contracts.Quotations.HandlingProviderLabels.Describe(s.HandlingProvider)}\nVị trí: {s.Latitude}, {s.Longitude} · {(string.IsNullOrEmpty(s.LocationConfirmationToken) ? "Chưa xác nhận" : "Đã xác nhận")}" +
                    (string.IsNullOrWhiteSpace(s.Note) ? "" : "\nGhi chú điểm: " + s.Note))) +
                "\n\n" + string.Join("\n\n", p.Payload.CargoLots.Select(l => $"{l.CargoName} · {l.Quantity} {l.Unit}\nTổng {l.WeightKg} kg\n{Point(l.PickupStopKey)} → {Point(l.DeliveryStopKey)}" +
                    (l.DeclaredValue.HasValue ? $"\nGiá trị khai báo: {l.DeclaredValue}" : "") + (string.IsNullOrWhiteSpace(l.HandlingNote) ? "" : "\nLưu ý: " + l.HandlingNote))) +
                "\n\n" + string.Join("\n", p.Validation.Issues.DistinctBy(i => (i.Field, i.Message)).Select(i => "• " + AiDraftIssuePresentation.Describe(i, p.Payload))) + "\n" + string.Join("\n", p.Validation.Warnings.Select(w => "• " + w));
        }
    }
    public AiTimePlanCard? PlanCard => value.Data.Plan is { } p ? new AiTimePlanCard(p, 1, value.Status == "Completed") : null;
    public bool ShowApplyPlanOrder => value.Status == "Completed" && value.Data.Plan is { SourceType: "Proposal", Assessment.Route.Improved: true };
    public AsyncRelayCommand ApplyPlanOrder { get; } = new(() => owner.ChangeCardStateAsync(value.Id, "ApplyPlanOrder"),
        () => !owner.IsBusy && !owner.HasUncertainWrite && owner.Proposal is { Status: "Prepared" } proposal &&
            value.Status == "Completed" && value.ProposalId == proposal.Id && value.Fingerprint == proposal.Fingerprint &&
            value.Data.Plan is { SourceType: "Proposal", Assessment.Route.Improved: true });
    public bool IsPending => value.Status == "Pending";
    public bool IsDeferred => value.Status == "Deferred";
    public bool HasResult => value.Result is { RequestId: > 0 };
    public string DetailHeading => HasResult ? "Nội dung đã lưu" : "Nội dung sẽ lưu";
    public bool CanAct => !owner.IsBusy && !owner.HasUncertainWrite && IsPending;
    private IReadOnlyList<AiCustomerChoice>? customerChoices;
    public IReadOnlyList<AiCustomerChoice> Customers => customerChoices ??= (value.Data.Customers ?? []).Select(c => new AiCustomerChoice(c,
        new AsyncRelayCommand(() => owner.SelectCustomerAsync(value.Id, c.Id), () => CanAct && (value.Data.Purpose == "Lookup" || c.Eligible)), value.SelectedCustomerId == c.Id)).ToArray();
    public bool ShowConfirm => value.Status == "Pending" && value.Data.Proposal?.Validation.CanCreateDraft == true;
    public AsyncRelayCommand Confirm { get; } = new(() => owner.ConfirmAsync(value.Id), () => !owner.IsBusy && !owner.HasUncertainWrite && value.Status == "Pending" && value.Data.Proposal?.Validation.CanCreateDraft == true);
    public AsyncRelayCommand Defer { get; } = new(() => owner.ChangeCardStateAsync(value.Id, "Defer"), () => !owner.IsBusy && value.Status == "Pending");
    public AsyncRelayCommand Resume { get; } = new(() => owner.ChangeCardStateAsync(value.Id, "Resume"), () => !owner.IsBusy && value.Status == "Deferred");
    public AsyncRelayCommand RequestChanges { get; } = new(() => { owner.RequestChanges(value.Id); return Task.CompletedTask; }, () => !owner.IsBusy && value.Status == "Pending");
    public AsyncRelayCommand Edit { get; } = new(() => owner.EditProposalRequested?.Invoke(value) ?? Task.CompletedTask, () => !owner.IsBusy && value.Status == "Pending");
    public AsyncRelayCommand PickLocation { get; } = new(() => owner.PickLocationRequested?.Invoke(value) ?? Task.CompletedTask, () => !owner.IsBusy && value.Status == "Pending");
    public AsyncRelayCommand OpenRequest { get; } = new(() => { if (value.Result is { RequestId: > 0 } result) owner.OpenRequestRequested?.Invoke(result.RequestId); return Task.CompletedTask; }, () => value.Result is { RequestId: > 0 });
    public void RefreshCommands()
    {
        foreach (var command in new[] { Confirm, Defer, Resume, RequestChanges, Edit, PickLocation, OpenRequest, ApplyPlanOrder }) command.NotifyCanExecuteChanged();
        foreach (var customer in Customers) customer.Select.NotifyCanExecuteChanged();
    }
    private static string Time(DateTimeOffset? value) => value?.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm 'UTC+7'", CultureInfo.InvariantCulture) ?? "Chưa có";
}
