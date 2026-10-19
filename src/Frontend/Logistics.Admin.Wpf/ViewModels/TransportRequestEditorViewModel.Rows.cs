using System.ComponentModel;
using System.Windows.Data;
using Logistics.Admin.Wpf.Commands;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed partial class TransportRequestEditorViewModel
{
    public event Action<string>? WarningRequested;

    public AsyncRelayCommand AddPickupCommand { get; private set; } = null!;
    public AsyncRelayCommand AddDeliveryCommand { get; private set; } = null!;
    public AsyncRelayCommand RemoveStopCommand { get; private set; } = null!;
    public AsyncRelayCommand MoveStopUpCommand { get; private set; } = null!;
    public AsyncRelayCommand MoveStopDownCommand { get; private set; } = null!;
    public AsyncRelayCommand AddCargoCommand { get; private set; } = null!;
    public AsyncRelayCommand RemoveCargoCommand { get; private set; } = null!;

    public ICollectionView PickupStops { get; private set; } = null!;
    public ICollectionView DeliveryStops { get; private set; } = null!;

    private void InitializeRowCommands()
    {
        PickupStops = new ListCollectionView(Stops)
        {
            Filter = value =>
                value is TransportRequestStopEditorItem stop
                && stop.StopType == "PICKUP"
        };

        DeliveryStops = new ListCollectionView(Stops)
        {
            Filter = value =>
                value is TransportRequestStopEditorItem stop
                && stop.StopType == "DELIVERY"
        };

        AddPickupCommand = RowCommand(
            () => AddStop("PICKUP"),
            () => CanEdit);

        AddDeliveryCommand = RowCommand(
            () => AddStop("DELIVERY"),
            () => CanEdit);

        RemoveStopCommand = RowCommand(
            RemoveSelectedStop,
            () => CanEdit && SelectedStop is not null);

        MoveStopUpCommand = RowCommand(
            () => MoveSelectedStop(-1),
            () => CanMoveSelectedStop(-1));

        MoveStopDownCommand = RowCommand(
            () => MoveSelectedStop(1),
            () => CanMoveSelectedStop(1));

        AddCargoCommand = RowCommand(
            AddCargo,
            () => CanEdit);

        RemoveCargoCommand = RowCommand(
            RemoveSelectedCargo,
            () => CanEdit && SelectedLot is not null);
    }

    private AsyncRelayCommand RowCommand(
        Action action,
        Func<bool> canExecute)
    {
        return RegisterCommand(new AsyncRelayCommand(
            () =>
            {
                action();
                return Task.CompletedTask;
            },
            canExecute));
    }

    private void AddStop(string stopType)
    {
        if (!CanEdit)
        {
            return;
        }

        var stop = new TransportRequestStopEditorItem
        {
            StopType = stopType
        };

        if (stopType == "PICKUP")
        {
            var deliveryIndex = -1;

            for (var index = 0; index < Stops.Count; index++)
            {
                if (Stops[index].StopType == "DELIVERY")
                {
                    deliveryIndex = index;
                    break;
                }
            }

            if (deliveryIndex >= 0)
            {
                Stops.Insert(deliveryIndex, stop);
            }
            else
            {
                Stops.Add(stop);
            }
        }
        else
        {
            Stops.Add(stop);
        }

        ReindexStops();
        SelectedStop = stop;

        StatusMessage = stopType == "PICKUP"
            ? "Đã thêm điểm lấy vào form. Chưa lưu."
            : "Đã thêm điểm giao vào form. Chưa lưu.";

        NotifyEditorStateChanged();
    }

    private void RemoveSelectedStop()
    {
        var stop = SelectedStop;

        if (!CanEdit || stop is null)
        {
            return;
        }

        var isReferenced = CargoLots.Any(lot =>
            lot.PickupStopKey == stop.ClientKey
            || lot.DeliveryStopKey == stop.ClientKey);

        if (isReferenced)
        {
            WarningRequested?.Invoke(
                "Điểm đang được các lô sau sử dụng:\n" + string.Join("\n", CargoLots.Where(l => l.PickupStopKey==stop.ClientKey || l.DeliveryStopKey==stop.ClientKey)
                    .Select(l => $"• Lô {CargoLots.IndexOf(l)+1}: {(string.IsNullOrWhiteSpace(l.CargoName) ? l.DisplayCode : l.CargoName)}")) + "\n\n" +
                "Hãy đổi điểm liên kết hoặc xóa lô liên quan " +
                "trước khi xóa điểm này.");

            return;
        }

        Stops.Remove(stop);
        SelectedStop = null;

        ReindexStops();

        StatusMessage = "Đã bỏ điểm khỏi form. Chưa lưu.";
        NotifyEditorStateChanged();
    }

    private bool CanMoveSelectedStop(int offset)
    {
        if (!CanEdit || SelectedStop is null)
        {
            return false;
        }

        var currentIndex = Stops.IndexOf(SelectedStop);
        var targetIndex = currentIndex + offset;

        if (currentIndex < 0
            || targetIndex < 0
            || targetIndex >= Stops.Count)
        {
            return false;
        }

        return Stops[targetIndex].StopType == SelectedStop.StopType;
    }

    private void MoveSelectedStop(int offset)
    {
        if (!CanMoveSelectedStop(offset))
        {
            return;
        }

        var currentIndex = Stops.IndexOf(SelectedStop!);

        Stops.Move(currentIndex, currentIndex + offset);

        ReindexStops();

        StatusMessage = "Đã đổi thứ tự điểm trong form. Chưa lưu.";
        NotifyEditorStateChanged();
    }

    private void ReindexStops()
    {
        for (var index = 0; index < Stops.Count; index++)
        {
            Stops[index].SequenceNumber = index + 1;
        }
    }

    private void AddCargo()
    {
        if (!CanEdit)
        {
            return;
        }

        var lot = new TransportRequestCargoEditorItem();

        CargoLots.Add(lot);
        SelectedLot = lot;

        StatusMessage =
            "Đã thêm lô hàng vào form. Chọn điểm lấy/giao và nhập thông tin.";

        NotifyEditorStateChanged();
    }

    private void RemoveSelectedCargo()
    {
        var lot = SelectedLot;

        if (!CanEdit || lot is null)
        {
            return;
        }

        CargoLots.Remove(lot);
        SelectedLot = null;

        StatusMessage = "Đã bỏ lô hàng khỏi form. Chưa lưu.";
        NotifyEditorStateChanged();
    }
}
