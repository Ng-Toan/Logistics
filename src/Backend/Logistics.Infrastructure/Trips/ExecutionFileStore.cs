using Logistics.Application.Common.Exceptions;
using Logistics.Application.Contracts;
using Microsoft.Extensions.Options;
using System.Security.Cryptography;

namespace Logistics.Infrastructure.Trips;

public sealed class ExecutionStorageOptions { public string RootPath { get; set; } = ""; }

internal sealed class ExecutionFileStore(IOptions<ExecutionStorageOptions> options, IContractEvidenceContentInspector inspector)
{
    private string Root()
    {
        var root = options.Value.RootPath;
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "Logistics.sln"))) repo = repo.Parent;
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root)
            || Path.GetFullPath(root).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(p => p.Equals("wwwroot", StringComparison.OrdinalIgnoreCase))
            || (repo is not null && Path.GetFullPath(root).StartsWith(repo.FullName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new ConflictException("Chưa thiết lập nơi lưu ảnh riêng tư và bền vững. Liên hệ quản trị để hoàn tất thiết lập trước khi tải bằng chứng.");
        return Path.GetFullPath(root);
    }
    public async Task ValidateAsync(string name, string mime, byte[] bytes, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.IndexOfAny(['/', '\\', ':']) >= 0
            || name.Any(char.IsControl) || bytes.Length is <= 0 or > 5_000_000)
            throw new BadRequestException("Tên hoặc kích thước ảnh không hợp lệ (tối đa 5.000.000 byte).");
        var ext = Path.GetExtension(name).ToLowerInvariant();
        var format = ext == ".png" && mime == "image/png" ? ContractEvidenceFormat.Png
            : ext is ".jpg" or ".jpeg" && mime == "image/jpeg" ? ContractEvidenceFormat.Jpeg : (ContractEvidenceFormat?)null;
        if (format is null || !await inspector.IsValidAsync(bytes, format.Value, ct))
            throw new BadRequestException("Chỉ nhận ảnh JPG/JPEG/PNG có nội dung hợp lệ.");
    }
    public async Task<string> PutAsync(byte[] bytes, CancellationToken ct)
    {
        using var pending = await PutPendingAsync(bytes, ct);
        pending.Retain();
        return pending.Key;
    }

    // Only this creation can obtain the cleanup handle; callers cannot supply a key
    // for deletion. The absolute root is captured once, including for cleanup.
    public async Task<PendingFile> PutPendingAsync(byte[] bytes, CancellationToken ct)
    {
        var path = Path.Combine(Root(), Guid.NewGuid().ToString("N") + ".bin");
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var pending = new PendingFile(path);
        try
        {
            await using (stream)
            {
                await stream.WriteAsync(bytes, ct);
                await stream.FlushAsync(ct);
            }
            return pending;
        }
        catch
        {
            pending.Dispose(); // Also remove a partial write after cancellation.
            throw;
        }
    }

    internal sealed class PendingFile : IDisposable
    {
        private readonly string path;
        private bool retained;
        internal PendingFile(string path) => this.path = path;
        public string Key => Path.GetFileName(path);
        public void Retain() => retained = true;
        public void Dispose()
        {
            if (retained) return;
            File.Delete(path);
            retained = true;
        }
    }
    public async Task<byte[]> ReadAsync(string key, long length, string hash, CancellationToken ct)
    {
        if (key.Length != 36 || !key.EndsWith(".bin") || !Guid.TryParseExact(key[..32], "N", out _) || length is <= 0 or > 5_000_000)
            throw new ConflictException("Metadata bằng chứng không hợp lệ.");
        var bytes = await File.ReadAllBytesAsync(Path.Combine(Root(), key), ct);
        if (bytes.LongLength != length || Convert.ToHexStringLower(SHA256.HashData(bytes)) != hash)
            throw new ConflictException("Bằng chứng không khớp hash; cần đối soát storage.");
        return bytes;
    }
}
