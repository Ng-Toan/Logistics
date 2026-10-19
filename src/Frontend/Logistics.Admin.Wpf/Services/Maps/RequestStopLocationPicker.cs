using System.Windows;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Maps;

namespace Logistics.Admin.Wpf.Services.Maps;

public sealed class RequestStopLocationPicker(IGeoApiClient geo, MapTileOptions tiles) : IRequestStopLocationPicker
{
    public Task<RequestLocationsSelection?> PickAsync(RequestStopLocationRequest request, Window owner,
        Func<RequestLocationsSelection, CancellationToken, Task<LocationSelectionOutcome>> apply,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var model = new RequestMapViewModel(request, geo, apply, cancellationToken);
        var window = new RequestMapWindow(model, tiles) { Owner = owner };
        using var registration = cancellationToken.Register(() => owner.Dispatcher.BeginInvoke(new Action(() => window.Close())));
        var accepted = window.ShowDialog();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(accepted == true ? model.Result : null);
    }
}
