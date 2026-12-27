using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Logistics.Infrastructure.AiAssistant;

internal static partial class AiProposalSpeech
{
    internal const string NoPreview = "Chưa có thẻ đề xuất để xem hoặc xác nhận. Bạn có thể yêu cầu mình chuẩn bị lại từ dữ kiện đã trao đổi.";

    // Free-form prose never grants authority to report a new action, even with an old receipt.
    // Actual action messages go through AiVerifiedDraftAction. This filter only reconciles the prose.
    internal static string Ground(string answer, bool hasPreview, bool canConfirm, bool hasReceipt)
    {
        var clauses = Clause().Matches(answer);
        var output = new StringBuilder(answer.Length);
        var removed = false;
        foreach (Match clause in clauses)
        {
            var plain = Plain(QuotedText().Replace(clause.Value, " ")).Trim();
            var action = ActionClaim().IsMatch(plain);
            var guidance = !hasPreview && CardReference().IsMatch(plain) || !canConfirm && ConfirmInstruction().IsMatch(plain);
            var unavailableLocation = !hasPreview && LocationInstruction().IsMatch(plain) && !Hypothetical().IsMatch(plain);
            if (unavailableLocation || (action || guidance || removed && FollowUp().IsMatch(plain)) && !Qualified().IsMatch(plain))
            {
                removed = true;
                continue;
            }
            output.Append(clause.Value);
        }
        if (!removed) return answer;
        var kept = output.ToString().Trim();
        return kept.Length == 0 ? NoPreview : kept + "\n\n" + NoPreview;
    }

    [GeneratedRegex(@"(?:“[^”]*”|«[^»]*»|""[^""]*""|(?<=\d)\.(?=\d)|\r?\n(?!\s*\r?\n|\s*(?:[-*#>]\s|\d+\.\s))|[^.!?\r\n])+[.!?]*|[.!?\r\n]")]
    private static partial Regex Clause();

    [GeneratedRegex(@"“[^”]*”|«[^»]*»|""[^""]*""|(?m)^\s*>.*")]
    private static partial Regex QuotedText();

    [GeneratedRegex(@"\b(?:da|vua)\s+(?:duoc\s+)?(?:chuan bi|soan|lap|cap nhat|tao|luu|ghi)(?:\s+(?:thanh cong|xong|duoc))?\s+(?:(?:mot|ban|ho so)\s+)?(?:de xuat|ban nhap|ban xem truoc|yeu cau|ho so|req-\d+)\b|\b(?:de xuat|ban nhap|ban xem truoc|yeu cau(?: van chuyen)?|ho so)\s+(?:(?:da|vua)\s+(?:duoc\s+)?(?:chuan bi|soan|lap|luu|tao|san sang)|vua roi|hien co|ben duoi|o tren)\b|\b(?:tao|luu)\s+(?:yeu cau|ho so|ban nhap)\s+(?:thanh cong|xong)\b")]
    private static partial Regex ActionClaim();

    [GeneratedRegex(@"\b(?:tren|tai|trong|vao)\s+the(?:\s+(?:xac nhan|de xuat|xem truoc|va xac nhan)\b|[.!?]|$)|\bthe\s+(?:xac nhan|de xuat|xem truoc)\s+(?:da|nam|ben duoi|o tren|nay)\b|\b(?:bam|nhan|mo|chon|thao tac|xem)\b[^.!?]{0,45}\b(?:the xac nhan|nut xac nhan|the de xuat|the xem truoc|nut tao nhap)\b")]
    private static partial Regex CardReference();

    [GeneratedRegex(@"\b(?:(?:vui long|hay|moi)\s+|(?:ban|anh|chi)\s+(?:(?:vui long|hay|nen|can(?: phai)?|phai|co the)\s+)?)(?:chon|xac nhan|mo|bam|nhan|ghim|nhap)\b[^.!?]{0,500}\b(?:ban do|the vi tri|the dia diem|nut chon diem|nut chon vi tri)\b|^\W*(?:chon|xac nhan|mo|bam|nhan|ghim|nhap)\b[^.!?]{0,500}\b(?:ban do|the vi tri|the dia diem|nut chon diem|nut chon vi tri)\b|\b(?:tren|tai|trong)\s+the\s+(?:ban do|vi tri|dia diem)\b")]
    private static partial Regex LocationInstruction();

    [GeneratedRegex(@"^\W*(?:neu|gia su|gia dinh|vi du)\b")]
    private static partial Regex Hypothetical();

    [GeneratedRegex(@"\b(?:bam|nhan|chon|thao tac)\b[^.!?]{0,40}\b(?:xac nhan tao|the xac nhan|nut xac nhan|nut tao nhap)\b|\b(?:ban|anh|chi)\s+(?:(?:vui long|hay|co the)\s+)?xac nhan\s+tao\b")]
    private static partial Regex ConfirmInstruction();

    [GeneratedRegex(@"\b(?:ban|anh|chi)\s+(?:(?:vui long|hay)\s+)?(?:xac nhan(?:\s+(?:nhe|de\s+tiep\s+tuc)\b|\s*[.!?]|$)|kiem tra[^.!?]{0,30}tren the\b)")]
    private static partial Regex FollowUp();

    [GeneratedRegex(@"^\W*(?:neu|gia su|gia dinh|vi du)\b|\b(?:khi co the|sau khi co the|de tao|cach tao|chua|khong|can|se)\s+(?:(?:ban|minh|toi|the|the xac nhan)\s+)?(?:tao|luu|chuan bi|duoc|co|bam|hien)\b|\b(?:yeu cau|ho so)\s+req[- ]?\d+\s+(?:da\s+)?(?:duoc\s+)?tao\s+(?:ngay|luc|vao)\b")]
    private static partial Regex Qualified();

    private static string Plain(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var character in text.Normalize(NormalizationForm.FormD).ToLowerInvariant())
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark || character is '*' or '_' or '\x60') continue;
            var plain = character == 'đ' ? 'd' : char.IsWhiteSpace(character) ? ' ' : character;
            if (plain != ' ' || result.Length == 0 || result[^1] != ' ') result.Append(plain);
        }
        return result.ToString();
    }
}
