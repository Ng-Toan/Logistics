using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.TransportRequests;

public sealed class CreateTransportRequestDraftRequest
    : TransportRequestDraftInput
{
    [Required]
    [RegularExpression("^(Manual|Excel)$", ErrorMessage = "Nguồn tạo yêu cầu chỉ nhận Manual hoặc Excel.")]
    public string SourceType { get; init; } = "Manual";

    public bool UseFrameworkAgreement { get; init; }

    public override IEnumerable<ValidationResult> Validate(
        ValidationContext validationContext)
    {
        foreach (var result in base.Validate(validationContext))
        {
            yield return result;
        }

        var hasExistingStop = Stops?.Any(
            stop => stop is not null && stop.Id.HasValue) == true;

        var hasExistingLot = CargoLots?.Any(
            lot => lot is not null && lot.Id.HasValue) == true;

        if (hasExistingStop || hasExistingLot)
        {
            yield return new ValidationResult(
                "Khi tạo yêu cầu mới, không được truyền ID điểm hoặc lô đã lưu.",
                new[] { nameof(Stops), nameof(CargoLots) });
        }
    }
}
