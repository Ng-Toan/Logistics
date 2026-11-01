using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Logistics.Application.Contracts;
using Microsoft.Extensions.Options;
using PdfSharp.Pdf.IO;
using SkiaSharp;

namespace Logistics.Infrastructure.Contracts;

public sealed class ContractStorageOptions
{
    public const string Section = "ContractStorage";
    public string RootPath { get; set; } = "";
}
// Keys are server generated opaque names. An unreferenced file is retained after an
// uncertain DB outcome; cleanup must reconcile DB references, never delete on timeout.
public sealed partial class ContractFileStore(IOptions<ContractStorageOptions> options) : IContractFileStore
{
    private string Root()
    {
        var root=options.Value.RootPath;
        if(!Path.IsPathFullyQualified(root) || !Directory.Exists(root))
            throw new ContractUnavailableException("Cần thư mục ContractStorage:RootPath riêng, ngoài webroot và có quyền truy cập.");
        if(Path.GetFullPath(root).Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar).Any(p=>string.Equals(p,"wwwroot",StringComparison.OrdinalIgnoreCase)))
            throw new ContractUnavailableException("Không được lưu bằng chứng trong webroot.");
        return Path.GetFullPath(root);
    }
    public async Task<string> PutAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        try
        {
        var root=Root();var key=Guid.NewGuid().ToString("N")+".bin";
        await using var output=new FileStream(Path.Combine(root,key),FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous | FileOptions.WriteThrough);
        await output.WriteAsync(bytes,ct);await output.FlushAsync(ct);output.Flush(true);return key;
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {throw new ContractUnavailableException("Không ghi được tài liệu hợp đồng; kiểm tra storage/quyền truy cập và tải lại trạng thái trước khi thử lại.");}
    }
    public async Task<byte[]> ReadAsync(string key,long length,string hash,CancellationToken ct)
    {
        try
        {
        if(!Key().IsMatch(key)) throw new ContractUnavailableException("Khóa lưu tài liệu không hợp lệ.");
        var path=Path.Combine(Root(),key);
        if(!File.Exists(path) || new FileInfo(path).Length!=length || length is <=0 or >20_000_000)
            throw new ContractUnavailableException("Tài liệu thiếu hoặc kích thước không khớp metadata.");
        var bytes=await File.ReadAllBytesAsync(path,ct);
        if(!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)),hash,StringComparison.Ordinal))
            throw new ContractUnavailableException("Hash tài liệu không khớp; không được gửi hoặc thay bằng file khác.");
        return bytes;
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {throw new ContractUnavailableException("Không đọc được tài liệu hợp đồng; kiểm tra storage/quyền truy cập, không thay tài liệu khác.");}
    }
    [GeneratedRegex(@"\A[0-9a-f]{32}\.bin\z")]private static partial Regex Key();
}

public sealed class ContractEvidenceInspector : IContractEvidenceContentInspector
{
    // Bounded input, page/pixel/frame count and complete decode. Original bytes are
    // never transformed. Decoder work is separately throttled to avoid aggregate load.
    private static readonly SemaphoreSlim Gate=new(2);
    public async Task<bool> IsValidAsync(ReadOnlyMemory<byte> bytes,ContractEvidenceFormat format,CancellationToken ct)
    {
        if(bytes.Length is <=0 or >5_000_000)return false;
        await Gate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if(format==ContractEvidenceFormat.Pdf)
            {
                using var stream=new MemoryStream(bytes.ToArray());
                using var pdf=PdfReader.Open(stream,PdfDocumentOpenMode.Import);
                if(pdf.PageCount<=0)return false;
                if(pdf.PageCount>100)throw new ContractFileTooLargeException("PDF vượt giới hạn tài nguyên kiểm tra 100 trang/file.");
                for(var i=0;i<pdf.PageCount;i++){ct.ThrowIfCancellationRequested();if(pdf.Pages[i].Width.Point<=0 || pdf.Pages[i].Height.Point<=0)return false;}
                return !pdf.SecuritySettings.IsEncrypted;
            }
            using var data=SKData.CreateCopy(bytes.Span);using var codec=SKCodec.Create(data);
            var expected=format==ContractEvidenceFormat.Png?SKEncodedImageFormat.Png:SKEncodedImageFormat.Jpeg;
            if(codec is null || codec.EncodedFormat!=expected || codec.Info.Width<=0 || codec.Info.Height<=0 || codec.FrameCount>1)return false;
            if((long)codec.Info.Width*codec.Info.Height>16_000_000)throw new ContractFileTooLargeException("Ảnh vượt giới hạn tài nguyên giải mã 16 triệu pixel/file.");
            using var bitmap=new SKBitmap(codec.Info.WithColorType(SKColorType.Bgra8888));
            return codec.GetPixels(bitmap.Info,bitmap.GetPixels())==SKCodecResult.Success;
        }
        catch(OperationCanceledException){throw;}
        catch(ContractFileTooLargeException){throw;}
        catch(Exception e) when(e is DllNotFoundException or TypeInitializationException)
        {throw new ContractUnavailableException("Bộ giải mã file chưa sẵn sàng trên máy chủ; kiểm tra native runtime, không coi file hợp lệ là file hỏng.");}
        catch(Exception e) when(e is not OutOfMemoryException){return false;}
        finally{Gate.Release();}
    }
}
