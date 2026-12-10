using Logistics.Application.Common.Exceptions;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Trips;
using Microsoft.Extensions.Options;

namespace Logistics.UnitTests.Trips;

public sealed class TripExecutionFileTests
{
    private static ExecutionFileStore Store()=>new(Options.Create(new ExecutionStorageOptions()),new ContractEvidenceInspector());
    [Theory]
    [InlineData("../image.png","image/png",1)]
    [InlineData("image.png","image/png",0)]
    [InlineData("image.png","image/png",5000001)]
    [InlineData("image.pdf","application/pdf",1)]
    [InlineData("image.png","image/jpeg",1)]
    [InlineData("image.jpg","image/jpeg",10)]
    public async Task UnsafeNamesOversizeEmptyOrInvalidContentAreRejectedBeforeStorage(string name,string mime,int length)
        => await Assert.ThrowsAsync<BadRequestException>(()=>Store().ValidateAsync(name,mime,new byte[length],default));
    [Fact]
    public async Task ActualImageFormatMustMatchDeclaredMimeAndExtension()
    {
        using var bitmap=new SkiaSharp.SKBitmap(2,2);using var image=SkiaSharp.SKImage.FromBitmap(bitmap);using var png=image.Encode(SkiaSharp.SKEncodedImageFormat.Png,100);
        await Store().ValidateAsync("image.png","image/png",png.ToArray(),default);
        await Assert.ThrowsAsync<BadRequestException>(()=>Store().ValidateAsync("image.jpg","image/jpeg",png.ToArray(),default));
    }

    [Fact]
    public async Task PendingWriteCleanupUsesItsCapturedRootAndPreservesRetainedFiles()
    {
        var root=Path.Combine(Path.GetTempPath(),"log35-store-"+Guid.NewGuid().ToString("N"));
        var other=Path.Combine(root,"other");Directory.CreateDirectory(other);
        try
        {
            var options=new ExecutionStorageOptions{RootPath=root};
            var store=new ExecutionFileStore(Options.Create(options),new ContractEvidenceInspector());
            var committed=await store.PutAsync([1,2,3],default);
            string pendingKey;
            using(var pending=await store.PutPendingAsync([4,5,6],default))
            {
                pendingKey=pending.Key;
                Assert.Equal(36,pendingKey.Length);Assert.True(Guid.TryParseExact(pendingKey[..32],"N",out _));
                // Configuration changes cannot redirect deletion into another storage.
                File.WriteAllBytes(Path.Combine(other,pendingKey),[7,8,9]);options.RootPath=other;
            }
            Assert.False(File.Exists(Path.Combine(root,pendingKey)));
            Assert.Equal(new byte[]{1,2,3},await File.ReadAllBytesAsync(Path.Combine(root,committed)));
            Assert.Equal(new byte[]{7,8,9},await File.ReadAllBytesAsync(Path.Combine(other,pendingKey)));
        }
        finally
        {
            var resolved=Path.GetFullPath(root);
            if(!resolved.StartsWith(Path.GetFullPath(Path.GetTempPath()),StringComparison.OrdinalIgnoreCase)
                || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(resolved),@"\Alog35-store-[a-f0-9]{32}\z"))throw new InvalidOperationException("Unsafe test cleanup.");
            Directory.Delete(resolved,true);
        }
    }

    [Fact]
    public async Task CancelledPendingWriteRemovesPartialFile()
    {
        var root=Path.Combine(Path.GetTempPath(),"log35-store-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var store=new ExecutionFileStore(Options.Create(new ExecutionStorageOptions{RootPath=root}),new ContractEvidenceInspector());
            using var cancelled=new CancellationTokenSource();cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>store.PutPendingAsync(new byte[5_000_000],cancelled.Token));
            Assert.Empty(Directory.GetFiles(root));
        }
        finally
        {
            var resolved=Path.GetFullPath(root);
            if(!resolved.StartsWith(Path.GetFullPath(Path.GetTempPath()),StringComparison.OrdinalIgnoreCase)
                || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(resolved),@"\Alog35-store-[a-f0-9]{32}\z"))throw new InvalidOperationException("Unsafe test cleanup.");
            Directory.Delete(resolved,true);
        }
    }
}
