using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Settings;
using SkiaSharp;

namespace Logistics.Infrastructure.Settings;

public static class SettingsContentValidation
{
    public static SystemSettingsData Validate(SystemSettingsData? input)
    {
        var errors=SystemSettingsValidation.Validate(input);
        if(errors.Count>0)throw new ValidationException(errors);
        var value=SystemSettingsValidation.Normalize(input!);
        if(value.LogoBytes is {} bytes) {
            using var stream=new SKMemoryStream(bytes);
            using var codec=SKCodec.Create(stream);
            if(codec is null || codec.Info.Width is <1 or >4096 || codec.Info.Height is <1 or >4096
                || (long)codec.Info.Width*codec.Info.Height>16_000_000)throw LogoError();
            using var bitmap=SKBitmap.Decode(bytes);
            if(bitmap is null)throw LogoError();
        }
        return value;
    }
    private static ValidationException LogoError()=>new(new Dictionary<string,string[]> {
        ["LogoBytes"]=["Logo không đọc được hoặc ảnh quá lớn; cần PNG/JPG hợp lệ, tối đa 4096 px mỗi chiều."] });
}
