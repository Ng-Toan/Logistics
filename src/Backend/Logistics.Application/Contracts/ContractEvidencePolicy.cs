namespace Logistics.Application.Contracts;

public enum ContractEvidenceFormat { Pdf, Jpeg, Png }
public sealed record ContractEvidenceFile(int Position, string OriginalName, string ContentType, ReadOnlyMemory<byte> Bytes);

// Production uses a real parser/decoder. No production fake is registered.
// Signature/extension matching alone is never proof that a file is valid.
public interface IContractEvidenceContentInspector
{
    Task<bool> IsValidAsync(ReadOnlyMemory<byte> bytes, ContractEvidenceFormat expectedFormat, CancellationToken cancellationToken);
}

public static class ContractEvidencePolicy
{
    public static async Task<IReadOnlyDictionary<string, string[]>> ValidateAsync(
        IReadOnlyList<ContractEvidenceFile>? files, ContractBusinessOptions options,
        IContractEvidenceContentInspector? inspector, CancellationToken cancellationToken = default)
    {
        Dictionary<string, string[]> errors = [];
        if (!options.IsValid) { errors["Configuration"] = ["Cấu hình giới hạn bằng chứng không hợp lệ."]; return errors; }
        if (files is null || files.Count == 0 || files.Count > options.MaxEvidenceFiles)
        { errors["Files"] = [$"Cần từ 1 đến {options.MaxEvidenceFiles} file bằng chứng."]; return errors; }
        if (files.Any(f => f is null) || !files.Select(f => f.Position).Order().SequenceEqual(Enumerable.Range(1, files.Count)))
        { errors["Files"] = ["Thứ tự file phải liên tục, không trùng từ 1."]; return errors; }
        if (files.Sum(f => (long)f.Bytes.Length) > options.MaxEvidenceTotalBytes)
            errors["Files"] = [$"Tổng dung lượng vượt {options.MaxEvidenceTotalBytes} byte."];
        for (var i = 0; i < files.Count; i++)
        {
            var f = files[i]; var key = $"Files[{i}]";
            if(!ContractInputValidation.IsEvidenceName(f.OriginalName))
            {errors[key]=["Tên file không hợp lệ; không chứa đường dẫn, ký tự điều khiển hoặc tên thiết bị."];continue;}
            if (f.Bytes.Length == 0 || f.Bytes.Length > options.MaxEvidenceFileBytes)
            { errors[key] = [$"File phải có nội dung và không vượt {options.MaxEvidenceFileBytes} byte."]; continue; }
            var format = Path.GetExtension(f.OriginalName ?? "").ToLowerInvariant() switch
            { ".pdf" => ContractEvidenceFormat.Pdf, ".jpg" or ".jpeg" => ContractEvidenceFormat.Jpeg, ".png" => ContractEvidenceFormat.Png, _ => (ContractEvidenceFormat?)null };
            var mime = format switch { ContractEvidenceFormat.Pdf => "application/pdf", ContractEvidenceFormat.Jpeg => "image/jpeg", ContractEvidenceFormat.Png => "image/png", _ => "" };
            if (format is null || !string.Equals(f.ContentType, mime, StringComparison.OrdinalIgnoreCase))
            { errors[key] = ["Chỉ nhận PDF/JPG/PNG có loại nội dung phù hợp."]; continue; }
            if (inspector is null)
            { errors[key] = ["Chưa có bộ kiểm tra nội dung file thực; không thể xác nhận bằng chứng hợp lệ."]; continue; }
            if (!await inspector.IsValidAsync(f.Bytes, format.Value, cancellationToken))
                errors[key] = ["Nội dung file không đúng định dạng hoặc bị lỗi."];
        }
        return errors;
    }
}
