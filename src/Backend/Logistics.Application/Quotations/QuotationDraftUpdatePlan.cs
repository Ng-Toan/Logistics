using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.Application.Quotations;

public sealed record QuotationDraftUpdatePlan(IReadOnlySet<long> RemovedIds, IReadOnlyDictionary<long, int> TemporarySequences)
{
    public static void CheckHeader(Quotation quote, UpdateQuotationDraftRequest input)
    {
        if (quote.Status != QuotationStatus.Draft || quote.RowVersion != input.RowVersion)
            throw new ConflictException("Báo giá đã thay đổi hoặc không còn DRAFT. Hãy tải lại trước khi sửa.");
        if (input.RequestId != quote.RequestId)
            throw Error("RequestId", "Không thể chuyển phiên bản báo giá sang yêu cầu khác khi sửa nháp.");
    }

    public static QuotationDraftUpdatePlan Build(long quotationId, IReadOnlyList<QuotationChargeItem> existing,
        IReadOnlyList<QuotationChargeInput> incoming)
    {
        var owned = existing.Where(i => i.QuotationId == quotationId).Select(i => i.Id).ToHashSet();
        for (var i = 0; i < incoming.Count; i++)
            if (incoming[i].Id is { } id && !owned.Contains(id))
                throw Error($"Items[{i}].Id", "Dòng phí không thuộc báo giá này hoặc đã bị xóa.");
        var retained = incoming.Where(i => i.Id.HasValue).Select(i => i.Id!.Value).ToHashSet();
        var removed = owned.Except(retained).ToHashSet();
        var occupied = existing.Select(i => i.SequenceNumber).Concat(incoming.Select(i => i.SequenceNumber)).ToHashSet();
        var temporary = int.MaxValue;
        var sequences = new Dictionary<long, int>();
        foreach (var item in existing.Where(i => owned.Contains(i.Id) && retained.Contains(i.Id)))
        {
            while (occupied.Contains(temporary)) temporary--;
            if (temporary < 1) throw Error("Items", "Không còn thứ tự tạm hợp lệ cho dòng phí.");
            sequences.Add(item.Id, temporary); occupied.Add(temporary--);
        }
        return new(removed, sequences);
    }
    private static ValidationException Error(string field, string message)
        => new(new Dictionary<string, string[]> { [field] = [message] });
}
