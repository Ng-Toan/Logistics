using System.Globalization;
using System.Net;
using Logistics.Application.Contracts;
using Logistics.Infrastructure.Email;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;
using QRCoder;

namespace Logistics.Infrastructure.Contracts;

public static class ContractMimeMessage
{
    public static ContractEmailPayload Freeze(ContractEmailPayload p)
    {
        static string H(string s)=>WebUtility.HtmlEncode(s);
        static string Money(decimal v)=>v.ToString("N0",CultureInfo.GetCultureInfo("vi-VN"));
        var html=$"<html lang=\"vi\"><body style=\"font-family:Segoe UI,Arial,sans-serif\"><h1>Hợp đồng đã ký {H(p.Number)}</h1><p>Phiên bản {p.Version}; hoàn tất ký: {p.SignedAt.ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm} (giờ Việt Nam).</p><p>Tổng khách thanh toán: <strong>{Money(p.Total)} VND</strong>. Tiền cọc: <strong>{Money(p.Deposit)} VND</strong>.</p><p><a href=\"__LOG25_PAYMENT_URL__\">Xem và thanh toán cọc</a></p><img alt=\"QR liên kết thanh toán cọc\" src=\"cid:__LOG25_QR_CID__\" width=\"200\" height=\"200\"/><p>Hạn bắt đầu thanh toán cọc là 48 giờ từ lần đầu hệ thống ghi nhận gửi email hợp đồng kèm link thành công; gửi lại không gia hạn. Quá hạn chưa thanh toán thì hợp đồng ngừng hiệu lực sau khi đối soát kết quả. Giao dịch bắt đầu trong hạn vẫn được xác minh.</p><p>Đính kèm đầy đủ bản ký đã được cố định. Email này không yêu cầu chấp thuận hợp đồng qua liên kết.</p></body></html>";
        return p with {Subject=$"Hợp đồng đã ký {p.Number} - phiên bản {p.Version}",HtmlTemplate=html,TemplateVersion=1};
    }

    public static async Task<MimeMessage> Build(ContractEmailPayload p,string link,SmtpOptions from,IContractFileStore store,CancellationToken ct)
    {
        if(!ContractEmailPolicy.IsPaymentUrl(link)||!MailboxAddress.TryParse(p.Recipient,out var recipient))throw new ContractUnavailableException("Email/link cọc không hợp lệ.");
        var message=new MimeMessage();message.From.Add(new MailboxAddress(from.FromName,from.FromEmail));message.To.Add(recipient);
        if(p.TemplateVersion!=1||string.IsNullOrWhiteSpace(p.Subject)||string.IsNullOrWhiteSpace(p.HtmlTemplate))throw new ContractUnavailableException("Thiếu template đã cố định; không tự dựng lại email lịch sử.");
        message.Subject=p.Subject;
        static string H(string s)=>WebUtility.HtmlEncode(s);
        using var qr=QRCodeGenerator.GenerateQrCode(link,QRCodeGenerator.ECCLevel.Q);using var png=new PngByteQRCode(qr);
        var body=new BodyBuilder();var image=body.LinkedResources.Add("deposit-qr.png",png.GetGraphic(8),ContentType.Parse("image/png"));image.ContentId=$"contract-{p.ContractId}-deposit-qr@logistics.invalid";
        body.HtmlBody=p.HtmlTemplate.Replace("__LOG25_PAYMENT_URL__",H(link),StringComparison.Ordinal).Replace("__LOG25_QR_CID__",image.ContentId,StringComparison.Ordinal);
        foreach(var file in p.Files){var bytes=await store.ReadAsync(file.StorageKey,file.Length,file.Hash,ct);body.Attachments.Add(file.Name,bytes,ContentType.Parse(file.ContentType));}
        message.Body=body.ToMessageBody();return message;
    }
}
public sealed class ContractEmailTransport(IOptions<SmtpOptions> smtp,IContractFileStore store) : IContractEmailTransport
{
    public async Task<ContractTransportResult> SendAsync(ContractEmailPayload payload,string link,CancellationToken ct)
    {
        MimeMessage message;
        try{message=await ContractMimeMessage.Build(payload,link,smtp.Value,store,ct);}
        catch(OperationCanceledException){return new("FAILED","CANCELLED_BEFORE_SMTP",true);}
        catch(Exception e)when(e is not OutOfMemoryException){return new("FAILED","FILE_OR_RECIPIENT_INVALID");}
        using(message)using(var client=new SmtpClient())
        {
            var sending=false;
            try
            {
                await client.ConnectAsync(smtp.Value.Host,smtp.Value.Port,SecureSocketOptions.StartTls,ct);
                await client.AuthenticateAsync(smtp.Value.Username,smtp.Value.Password,ct);
                sending=true;await client.SendAsync(message,ct);
                // A disconnect failure cannot undo the successful SMTP acknowledgement.
                try{await client.DisconnectAsync(true,CancellationToken.None);}catch(Exception e)when(e is not OutOfMemoryException){}
                return new("SENT",null);
            }
            catch(SmtpCommandException e)when(e.ErrorCode is SmtpErrorCode.RecipientNotAccepted or SmtpErrorCode.SenderNotAccepted or SmtpErrorCode.MessageNotAccepted)
            {return new("FAILED","SMTP_REJECTED",(int)e.StatusCode>=400&&(int)e.StatusCode<500);}
            catch(AuthenticationException){return new("FAILED","SMTP_CONFIGURATION");}
            catch(SslHandshakeException){return new("FAILED","SMTP_CONFIGURATION");}
            catch(Exception e)when(e is not OutOfMemoryException)
            {return sending?new("UNKNOWN","SMTP_OUTCOME_UNKNOWN"):new("FAILED","SMTP_CONNECT_FAILED",true);}
        }
    }
}
public sealed class UnavailableContractDepositGateway : IContractDepositGateway
{
    public Task<ContractDepositLink> GetOrCreateAsync(long id,CancellationToken ct)=>throw new ContractUnavailableException("Chưa tích hợp adapter link cọc chính thức của Khiêm.");
    public Task<ContractDepositState> ReadAsync(long id,CancellationToken ct)=>throw new ContractUnavailableException("Chưa tích hợp adapter đọc trạng thái cọc của Khiêm.");
}
