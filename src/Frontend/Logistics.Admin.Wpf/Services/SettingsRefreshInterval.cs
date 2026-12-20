using System.Windows.Threading;

namespace Logistics.Admin.Wpf.Services;

internal static class SettingsRefreshInterval
{
    public static async Task ApplyAsync(DispatcherTimer timer,CancellationToken ct)
    {
        var settings=SystemSettingsApiClient.Current;if(settings is null)return;
        try {
            var defaults=await settings.DefaultsAsync(ct);
            if(!ct.IsCancellationRequested && defaults.AdminAutoRefreshSeconds is >=15 and <=120)
                timer.Interval=TimeSpan.FromSeconds(defaults.AdminAutoRefreshSeconds);
        } catch(SystemSettingsApiException) { /* Keep the last working interval while the API is unavailable. */ }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { }
    }
}
