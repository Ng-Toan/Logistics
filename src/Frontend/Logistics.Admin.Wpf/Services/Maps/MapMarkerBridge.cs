using System.Text.Json;

namespace Logistics.Admin.Wpf.Services.Maps;

public sealed class MapMarkerBridge
{
    private string? _snapshot;
    private Action<string>? _send;

    public void SetSnapshot(MapRenderSnapshot snapshot)
    {
        // Serialize immediately so later mutations cannot change a pending snapshot.
        _snapshot = JsonSerializer.Serialize(new { type = "snapshot", state = snapshot });
        _send?.Invoke(_snapshot);
    }

    public void SetReady(Action<string> send)
    {
        _send = send;
        if (_snapshot is not null) _send(_snapshot);
    }

    public void SetNotReady() => _send = null;
}
