using System.Diagnostics;
using System.IO;

namespace Logistics.Admin.Wpf.Services;

public interface ISettingsPreviewLauncher
{
    Task OpenAsync(SettingsPreviewFile preview,CancellationToken ct);
}
public sealed class SettingsPreviewLauncher : ISettingsPreviewLauncher
{
    public async Task OpenAsync(SettingsPreviewFile preview,CancellationToken ct)
    {
        if(preview.Extension is not (".pdf" or ".html"))throw new ArgumentException("Unsupported preview type.");
        var directory=Path.Combine(Path.GetTempPath(),"Logistics","SettingsPreview");Directory.CreateDirectory(directory);
        var path=Path.Combine(directory,Guid.NewGuid().ToString("N")+preview.Extension);
        await File.WriteAllBytesAsync(path,preview.Bytes,ct);
        ct.ThrowIfCancellationRequested();
        Process.Start(new ProcessStartInfo(path){UseShellExecute=true});
    }
}
