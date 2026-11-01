namespace Logistics.Application.Contracts;

public sealed record ContractEmailFile(string StorageKey,string Name,string ContentType,long Length,string Hash);
public sealed record ContractEmailPayload(long ContractId,string Number,int Version,string Recipient,decimal Total,decimal Deposit,
    DateTimeOffset SignedAt,IReadOnlyList<ContractEmailFile> Files,string? Subject=null,string? HtmlTemplate=null,int TemplateVersion=1);
public interface IContractEmailProtector
{
    string Protect(string value);
    string Unprotect(string value);
}
public sealed class ContractEmailOptions
{
    public const string Section="ContractEmail";
    public bool Enabled {get;set;}
    public string KeyRingPath {get;set;}="";
    public string ApplicationName {get;set;}="Logistics.Contracts";
    public int LeaseSeconds {get;set;}=120;
    public int SmtpTimeoutSeconds {get;set;}=60;
    public int PollSeconds {get;set;}=5;
    public string PaymentPublicOrigin {get;set;}="";
    public bool IsValid=>LeaseSeconds>SmtpTimeoutSeconds&&SmtpTimeoutSeconds>0&&PollSeconds>0;
}
public sealed record ContractTransportResult(string State,string? ErrorCode,bool Transient=false);
public sealed class ContractRecipientChangedException : Exception;
public sealed record ContractRecoveryDecision(ContractTransportResult Result,DateTimeOffset? SuccessAt,bool CloseAttempt);
public interface IContractEmailTransport
{
    Task<ContractTransportResult> SendAsync(ContractEmailPayload payload,string paymentLink,CancellationToken ct);
}
public static class ContractEmailPolicy
{
    public static ContractRecoveryDecision Recover(string outcome,bool completed,DateTimeOffset? success,string? error,bool transient)
        =>completed ? outcome switch {
            "SENT" when success is not null=>new(new("SENT",null),success,false),
            "FAILED" or "UNKNOWN"=>new(new(outcome,error,transient),null,false),
            _=>new(new("UNKNOWN","ACK_METADATA_INCOMPLETE"),null,false)
        } : new(new("UNKNOWN","LEASE_EXPIRED"),null,true);
    public static TimeSpan? RetryDelay(int cycleAttempt,bool transient)
        =>!transient?null:cycleAttempt switch {1=>TimeSpan.FromMinutes(1),2=>TimeSpan.FromMinutes(5),3=>TimeSpan.FromMinutes(15),_=>null};
    public static bool IsPaymentUrl(string? value)=>Uri.TryCreate(value,UriKind.Absolute,out var uri)&&uri.Scheme=="https"&&string.IsNullOrEmpty(uri.UserInfo)&&string.IsNullOrEmpty(uri.Fragment);
    public static bool IsSystemPaymentUrl(string? value,string? origin)=>IsPaymentUrl(value)&&IsPaymentUrl(origin)
        &&string.Equals(new Uri(value!).GetLeftPart(UriPartial.Authority),new Uri(origin!).GetLeftPart(UriPartial.Authority),StringComparison.OrdinalIgnoreCase);
}
