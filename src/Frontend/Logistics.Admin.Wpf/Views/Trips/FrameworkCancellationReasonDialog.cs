using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

internal sealed class FrameworkCancellationReasonDialog : Window
{
    private readonly Func<string, Task<ModalSubmitResult>>? _onSubmit;
    private readonly TextBox _reason;
    private readonly TextBlock _error;
    private readonly Button _confirm;
    private readonly Button _cancel;
    private bool _submitting;
    private bool _uncertainLocked;
    private bool _closeRequestedDuringSubmit;

    public string? Reason { get; private set; }
    public bool OutcomeUnknown => _uncertainLocked;
    internal bool CloseRequestedDuringSubmit => _closeRequestedDuringSubmit;

    public FrameworkCancellationReasonDialog(
        TripSummaryResponse trip,
        FrameworkCancellation option,
        Func<string, Task<ModalSubmitResult>>? onSubmit = null)
    {
        _onSubmit = onSubmit;
        Title = "Hủy chuyến và đơn";
        Width = 490;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        NameScope.SetNameScope(this, new NameScope());

        void Register(string name, FrameworkElement element)
        {
            element.Name = name;
            RegisterName(name, element);
        }

        var form = new StackPanel { Margin = new Thickness(20) };
        form.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = $"{trip.TripCode} · {trip.RequestCode} · {trip.CustomerName}\n" +
                $"{option.AgreementNumber} · {option.Status} · {option.Amount:N0} đ\n\n" +
                "Không thể phân công lần đầu. Bạn có thể quay lại để chờ hợp đồng có hiệu lực. " +
                "Xác nhận sẽ hủy cả chuyến và đơn, giữ lịch sử và giá đã duyệt.\n\nLý do hủy (bắt buộc)"
        });

        _reason = new TextBox
        {
            MinHeight = 68,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true
        };
        Register("ReasonInput", _reason);
        form.Children.Add(_reason);

        _error = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(180, 35, 24)),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 6, 0, 0)
        };
        Register("ReasonError", _error);
        form.Children.Add(_error);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };

        _cancel = new Button
        {
            Content = "Quay lại",
            IsCancel = true,
            Padding = new Thickness(12, 6, 12, 6)
        };
        Register("CancelButton", _cancel);
        buttons.Children.Add(_cancel);

        _confirm = new Button
        {
            Content = "Xác nhận hủy",
            IsDefault = true,
            IsEnabled = false,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(8, 0, 0, 0)
        };
        Register("ConfirmButton", _confirm);
        buttons.Children.Add(_confirm);
        form.Children.Add(buttons);

        _reason.TextChanged += (_, _) => UpdateConfirmEnabled();
        _confirm.Click += async (_, _) => await SubmitAsync();

        Content = form;
        Closing += (_, args) =>
        {
            if (!_submitting)
            {
                return;
            }

            args.Cancel = true;
            _closeRequestedDuringSubmit = true;
            ShowError("Đang gửi yêu cầu hủy, vui lòng chờ kết quả…");
        };
        Loaded += (_, _) => _reason.Focus();
    }

    private void UpdateConfirmEnabled()
    {
        _confirm.IsEnabled = !_submitting
            && !_uncertainLocked
            && !string.IsNullOrWhiteSpace(_reason.Text);
    }

    private void ShowError(string? message)
    {
        _error.Text = message ?? string.Empty;
        _error.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task SubmitAsync()
    {
        if (_submitting || _uncertainLocked)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_reason.Text))
        {
            ShowError("Vui lòng nhập lý do hủy.");
            return;
        }

        var snapshot = _reason.Text.Trim();
        Reason = snapshot;
        if (_onSubmit is null)
        {
            DialogResult = true;
            return;
        }

        _submitting = true;
        _closeRequestedDuringSubmit = false;
        _reason.IsEnabled = false;
        _confirm.IsEnabled = false;
        _cancel.IsEnabled = false;
        ShowError("Đang gửi yêu cầu hủy…");

        ModalSubmitResult result;
        try
        {
            result = await _onSubmit(snapshot);
        }
        catch (Exception ex)
        {
            result = ModalSubmitResult.UncertainResult(
                UserFacingError.Format(ex, UserFacingError.DefaultUncertainMessage));
        }

        _submitting = false;
        if (result.Outcome == ModalSubmitOutcome.ConfirmedSuccess)
        {
            DialogResult = true;
            return;
        }

        if (result.Outcome == ModalSubmitOutcome.Uncertain)
        {
            _uncertainLocked = true;
            _reason.IsEnabled = false;
            _confirm.IsEnabled = false;
            _cancel.IsEnabled = true;
            ShowError(result.Message ?? UserFacingError.DefaultUncertainMessage);
            return;
        }

        _reason.IsEnabled = true;
        _cancel.IsEnabled = true;
        ShowError(result.Message ?? "Không thể hủy chuyến và đơn. Vui lòng kiểm tra lại.");
        UpdateConfirmEnabled();
        _reason.Focus();
    }
}
