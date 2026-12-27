using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Drivers;

namespace Logistics.Admin.Wpf.Views.Drivers;

internal sealed class DriverActionReasonDialog : Window
{
    private readonly Func<string, Task<ModalSubmitResult>>? _onSubmit;
    private readonly TextBox _input;
    private readonly TextBlock _error;
    private readonly Button _confirm;
    private readonly Button _cancel;
    private readonly int _maxLength;
    private bool _submitting;
    private bool _uncertainLocked;
    private bool _closeRequestedDuringSubmit;

    public DriverActionReasonDialog(
        string title,
        int maxLength = 500,
        Func<string, Task<ModalSubmitResult>>? onSubmit = null)
    {
        _maxLength = Math.Clamp(maxLength, 1, 500);
        _onSubmit = onSubmit;
        Title = title;
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 14;
        Background = new SolidColorBrush(Color.FromRgb(245, 247, 251));
        Resources.MergedDictionaries.Add(new() { Source = new Uri("/Logistics.Admin.Wpf;component/Views/Quotes/QuoteStyles.xaml", UriKind.Relative) });
        Resources.MergedDictionaries.Add(new() { Source = new Uri("/Logistics.Admin.Wpf;component/Views/Quotes/QuoteListStyles.xaml", UriKind.Relative) });
        NameScope.SetNameScope(this, new NameScope());

        void Name(string name, FrameworkElement element)
        {
            element.Name = name;
            RegisterName(name, element);
        }

        var root = new StackPanel();
        var heading = new TextBlock
        {
            Text = title,
            FontSize = 21,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new(24, 22, 24, 16)
        };
        root.Children.Add(heading);

        var fields = new StackPanel();
        fields.Children.Add(new TextBlock { Text = "Lý do *", Margin = new(0, 0, 0, 6) });
        _input = new TextBox
        {
            Height = 100,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            VerticalContentAlignment = VerticalAlignment.Top,
            Padding = new(10, 8, 10, 8),
            MaxLength = _maxLength
        };
        Name("ReasonInput", _input);
        fields.Children.Add(_input);

        _error = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(180, 35, 24)),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new(0, 5, 0, 0)
        };
        Name("ReasonError", _error);
        fields.Children.Add(_error);

        var count = new TextBlock
        {
            Text = $"0/{_maxLength}",
            HorizontalAlignment = HorizontalAlignment.Right,
            Style = (Style)FindResource("Hint"),
            Margin = new(0, 4, 0, 0)
        };
        fields.Children.Add(count);
        root.Children.Add(new Border
        {
            Style = (Style)FindResource("Card"),
            Margin = new(24, 0, 24, 18),
            Child = fields
        });

        _confirm = new Button
        {
            Content = "Xác nhận",
            Tag = "Checkmark24",
            Height = 40,
            Style = (Style)FindResource("WorkspacePrimaryButton"),
            IsDefault = true,
            IsEnabled = false
        };
        Name("ConfirmReasonButton", _confirm);

        _cancel = new Button
        {
            Content = "Hủy",
            Tag = "Dismiss24",
            Height = 40,
            Style = (Style)FindResource("WorkspaceToolbarButton"),
            IsCancel = true,
            Margin = new(0, 0, 8, 0)
        };
        Name("CancelReasonButton", _cancel);

        _input.TextChanged += (_, _) =>
        {
            var message = DriverProfileValidation.ReasonError(_input.Text, _maxLength);
            ShowError(message);
            UpdateConfirmEnabled();
            count.Text = $"{_input.Text.Length}/{_maxLength}";
        };

        _confirm.Click += async (_, _) => await SubmitAsync();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        buttons.Children.Add(_cancel);
        buttons.Children.Add(_confirm);
        root.Children.Add(new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(220, 229, 241)),
            BorderThickness = new(0, 1, 0, 0),
            Padding = new(24, 14, 24, 14),
            Child = buttons
        });

        Content = root;
        Closing += (_, args) =>
        {
            if (!_submitting)
            {
                return;
            }

            args.Cancel = true;
            _closeRequestedDuringSubmit = true;
            ShowError("Đang gửi yêu cầu lên máy chủ, vui lòng chờ kết quả…");
        };
        Loaded += (_, _) => _input.Focus();
    }

    public string? Reason { get; private set; }
    public bool OutcomeUnknown => _uncertainLocked;
    internal bool CloseRequestedDuringSubmit => _closeRequestedDuringSubmit;

    private void UpdateConfirmEnabled()
    {
        _confirm.IsEnabled = !_submitting
            && !_uncertainLocked
            && DriverProfileValidation.ReasonError(_input.Text, _maxLength) is null;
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

        if (DriverProfileValidation.ReasonError(_input.Text, _maxLength) is { } validationError)
        {
            ShowError(validationError);
            return;
        }

        var snapshot = _input.Text.Trim();
        Reason = snapshot;

        if (_onSubmit is null)
        {
            DialogResult = true;
            return;
        }

        _submitting = true;
        _closeRequestedDuringSubmit = false;
        _input.IsEnabled = false;
        _cancel.IsEnabled = false;
        _confirm.IsEnabled = false;
        ShowError("Đang gửi yêu cầu…");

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
            _input.IsEnabled = false;
            _confirm.IsEnabled = false;
            _cancel.IsEnabled = true;
            _closeRequestedDuringSubmit = false;
            ShowError(result.Message ?? UserFacingError.DefaultUncertainMessage);
            return;
        }

        _closeRequestedDuringSubmit = false;
        _input.IsEnabled = true;
        _cancel.IsEnabled = true;
        ShowError(result.Message ?? "Không thể hoàn tất thao tác. Vui lòng kiểm tra lại.");
        UpdateConfirmEnabled();
        _input.Focus();
    }
}
