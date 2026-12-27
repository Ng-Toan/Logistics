namespace Logistics.Admin.Wpf.Services;

internal enum ModalSubmitOutcome
{
    ConfirmedSuccess,
    KnownRejection,
    Uncertain
}

internal sealed record ModalSubmitResult(ModalSubmitOutcome Outcome, string? Message = null)
{
    public static ModalSubmitResult Success() => new(ModalSubmitOutcome.ConfirmedSuccess);
    public static ModalSubmitResult Rejected(string message) => new(ModalSubmitOutcome.KnownRejection, message);
    public static ModalSubmitResult UncertainResult(string message) => new(ModalSubmitOutcome.Uncertain, message);
}
