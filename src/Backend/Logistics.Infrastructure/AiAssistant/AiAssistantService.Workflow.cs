using System.Text.Json;
using Logistics.Application.AiAssistant;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.AiAssistant;

internal sealed partial class AiAssistantService
{
    private async Task<JsonElement> SearchCustomersAsync(AiConversation original, Guid lease, JsonElement args, CancellationToken ct)
    {
        var purpose = args.TryGetProperty("purpose", out var requested) ? requested.GetString()! : "Lookup";
        var c = await OwnedAsync(original.Id, ct); var workflow = AiWorkflow.Read(c.Workflow);
        var draft = purpose is "SelectForDraft" or "ChangeDraftCustomer";
        if (draft && c.RequestId is not null)
            return AiJson.Element(new { error = "ReadOnlyContext", guidance = "Hội thoại này phân tích hồ sơ đã lưu." });
        var query = args.GetProperty("query").GetString()!.Trim();
        var page = args.TryGetProperty("page", out var number) ? number.GetInt32() : 1;
        var matches = await QueryCustomerSearchPage(query, page)
            .Select(x => new AiCustomerOption(x.Id, x.CustomerCode, x.CustomerName, x.Type.ToString(), x.IsActive && x.EmailVerifiedAt != null))
            .ToArrayAsync(ct);
        var proposal = await db.Set<AiProposal>().AsNoTracking().SingleOrDefaultAsync(p => p.ConversationId == c.Id, ct);
        if (draft && proposal?.Status == "Created")
            return AiJson.Element(new { error = "ProposalAlreadyCreated", guidance = "Mở cuộc trao đổi mới nếu cần soạn đề xuất khác." });
        var selected = c.SelectedCustomerId ?? (proposal is null ? null : AiJson.Read<CreateTransportRequestDraftRequest>(proposal.Payload).CustomerId);
        if (purpose == "SelectForDraft" && selected is { } selectedId)
        {
            await customers.EnsureEligibleForRequestAsync(selectedId, ct);
            return AiJson.Element(new { selectedCustomerRetained = true,
                guidance = "Giữ khách của đề xuất. Chỉ khi Admin yêu cầu đổi khách mới dùng ChangeDraftCustomer." });
        }
        var readOnlyLookup = purpose == "Lookup" || (purpose == "ClarifyLookup" && matches.Length == 1);
        if (readOnlyLookup && matches.Length == 1 && workflow.ViewedCustomerId != matches[0].Id)
        {
            try
            {
                await using var viewTx = await db.Database.BeginTransactionAsync(ct);
                var current = await LockAsync(c.Id, ct);
                await RequireLeaseAsync(c.Id, lease, ct);
                current.Workflow = AiJson.Write(AiWorkflow.Read(current.Workflow) with { ViewedCustomerId = matches[0].Id });
                await db.SaveChangesAsync(ct);
                await viewTx.CommitAsync(ct);
            }
            catch
            {
                db.ChangeTracker.Clear();
                throw;
            }
        }
        if (readOnlyLookup || matches.Length == 0)
        {
            var details = readOnlyLookup && matches.Length == 1 ? await db.Customers.AsNoTracking().Where(x => x.Id == matches[0].Id)
                .Select(x => new { x.Email, x.Phone, x.IsActive, EmailVerified = x.EmailVerifiedAt != null }).SingleOrDefaultAsync(ct) : null;
            return AiJson.Element(new { customers = matches.Take(10), hasMore = matches.Length > 10, details,
                guidance = "Kết quả tra cứu không thay đổi khách của đề xuất." });
        }
        var cardPurpose = draft ? "Draft" : "Lookup";
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            c = await LockAsync(c.Id, ct);
            await RequireLeaseAsync(c.Id, lease, ct);
            var old = await db.Set<AiConversationCard>().Where(k => k.ConversationId == c.Id && k.Kind == "CustomerChoice" && k.Status == "Pending").ToArrayAsync(ct);
            var same = old.FirstOrDefault(k => k.ProposalVersion == (draft ? proposal?.Version : null) &&
                AiJson.Read<AiCardPayload>(k.Payload).Purpose == cardPurpose &&
                AiJson.Write(AiJson.Read<AiCardPayload>(k.Payload).Customers) == AiJson.Write(matches.Take(10).ToArray()));
            if (same is null)
            {
                foreach (var card in old.Where(k => AiJson.Read<AiCardPayload>(k.Payload).Purpose == cardPurpose)) card.Status = "Invalidated";
                await AddCardAsync(c.Id, lease, "CustomerChoice", new(Customers: matches.Take(10).ToArray(), Purpose: cardPurpose), draft ? proposal : null, ct);
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
        return AiJson.Element(new { customers = matches.Take(10), hasMore = matches.Length > 10, purpose = cardPurpose,
            interaction = new { state = "AwaitingCustomer", purpose = cardPurpose } });
    }

    private async Task<string> ToolBasisAsync(Guid conversation, Guid lease, string name, JsonElement args, CancellationToken ct)
    {
        // Reauthorize even for a skipped duplicate. Never cache eligibility/receipt/owner decisions.
        await AdminAsync(ct); await RequireLeaseAsync(conversation, lease, ct);
        var c = await OwnedAsync(conversation, ct);
        var p = await db.Set<AiProposal>().AsNoTracking().SingleOrDefaultAsync(x => x.ConversationId == conversation, ct);
        if (name is "get_request_context" or "preview_transport_plan" or "analyze_transport")
        {
            var code = RequestCodeArgument(args);
            var sources = await RequestSourcesAsync(c, code, ct);
            if (code is not null || c.RequestId.HasValue || name == "get_request_context")
                return AiJson.Write(sources);
        }
        long? customerId = c.SelectedCustomerId;
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("payload", out var payload) &&
            payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("customerId", out var customer) &&
            customer.ValueKind == JsonValueKind.Number && customer.TryGetInt64(out var id)) customerId = id;
        var customerState = await db.Customers.AsNoTracking().Where(x => x.Id == customerId)
            .Select(x => new { x.Id, x.RowVersion, x.IsActive, x.EmailVerifiedAt }).SingleOrDefaultAsync(ct);
        object? search = null;
        if (name == "search_customers" && args.ValueKind == JsonValueKind.Object && args.TryGetProperty("query", out var term) && term.ValueKind == JsonValueKind.String)
        {
            var query = term.GetString()!.Trim();
            var page = args.TryGetProperty("page", out var number) && number.ValueKind == JsonValueKind.Number &&
                number.TryGetInt32(out var pageValue) && pageValue is >= 1 and <= 100 ? pageValue : 1;
            search = await QueryCustomerSearchPage(query, page)
                .Select(x => new { x.Id, x.RowVersion, x.IsActive, x.EmailVerifiedAt })
                .ToArrayAsync(ct);
        }
        // Validate live receipts if present; only a validity flag enters the keyed fingerprint.
        var receiptsValid = true;
        if (p is not null)
            foreach (var stop in AiJson.Read<CreateTransportRequestDraftRequest>(p.Payload).Stops.Where(s => !string.IsNullOrEmpty(s.LocationConfirmationToken)))
                try { locations.Validate(stop); } catch { receiptsValid = false; }
        return AiJson.Write(new { c.SelectedCustomerId, p?.Fingerprint, p?.Validation, p?.Status,
            planBasis = name == "analyze_transport" && args.ValueKind == JsonValueKind.Object && args.TryGetProperty("action", out var action)
                && action.ValueKind == JsonValueKind.String && action.GetString() == "Review" ? p?.Plan : null,
            customerState, search, receiptsValid });
    }

    private IQueryable<Customer> QueryCustomerSearchPage(string query, int page)
    {
        var text = query.Trim().ToLowerInvariant();
        var source = db.Customers.AsNoTracking();
        var filtered = db.Database.IsNpgsql()
            ? source.Where(x =>
                EF.Functions.Collate(x.CustomerCode, "pg_c_utf8").ToLower().Contains(text)
                || EF.Functions.Collate(x.CustomerName, "pg_c_utf8").ToLower().Contains(text))
            : source.Where(x =>
                x.CustomerCode.ToLower().Contains(text)
                || x.CustomerName.ToLower().Contains(text));

        return filtered
            .OrderBy(x => x.CustomerCode)
            .Skip((page - 1) * 10)
            .Take(11);
    }
}
