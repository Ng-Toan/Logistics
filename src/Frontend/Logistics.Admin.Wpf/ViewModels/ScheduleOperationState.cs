namespace Logistics.Admin.Wpf.ViewModels;

// Accessed on the UI thread. Invalidating a view also invalidates pending dialogs/results.
internal sealed class ScheduleOperationState
{
    private int _version;
    public bool IsBusy { get; private set; }
    public int Invalidate() => ++_version;
    public bool IsCurrent(int version) => version == _version;

    public bool TryBegin(out int version)
    {
        version = _version;
        if (IsBusy) return false;
        IsBusy = true;
        version = Invalidate();
        return true;
    }

    public void End() => IsBusy = false;
}
