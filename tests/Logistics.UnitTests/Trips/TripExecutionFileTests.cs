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
}
