using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Requests;

namespace Logistics.Admin.Wpf.Views.Payroll;

public partial class PayrollInputWindow : Window
{
    private readonly List<Func<string>> _readFields = [];
    private readonly List<Control> _controls = [];
    private readonly Func<string[], string?> _validate;
    private readonly Func<string[], Task<ModalSubmitResult>>? _onSubmit;
    private FrameworkElement? _firstField;
    private bool _submitting;
    private bool _uncertainLocked;
    private bool _closeRequestedDuringSubmit;

    internal string[] Values { get; private set; } = [];
    internal bool OutcomeUnknown => _uncertainLocked;
    internal bool CloseRequestedDuringSubmit => _closeRequestedDuringSubmit;

    internal PayrollInputWindow(
        string title,
        string hint,
        IEnumerable<(string Label, string Value)> fields,
        Func<string[], string?> validate,
        Func<string[], Task<ModalSubmitResult>>? onSubmit = null)
    {
        InitializeComponent();
        Title = title;
        HintText.Text = hint;
        _validate = validate;
        _onSubmit = onSubmit;
        foreach (var (label, value) in fields)
        {
            AddTextField(label, value);
        }

        Closing += (_, args) =>
        {
            if (!_submitting)
            {
                return;
            }

            args.Cancel = true;
            _closeRequestedDuringSubmit = true;
            Error.Text = "Đang gửi dữ liệu lên máy chủ, vui lòng chờ kết quả…";
        };

        Loaded += (_, _) =>
        {
            if (_firstField?.Focus() == false)
            {
                _firstField.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            }
        };
    }

    internal void AddTextField(string label, string value)
    {
        var box = new TextBox { Text = value, MaxLength = 500 };
        AddField(label, box, () => box.Text);
    }

    internal void AddDateTimeField(string label, string value, DateTime start, DateTime end)
    {
        var picker = new RequestDateTimePicker { HorizontalAlignment = HorizontalAlignment.Left };
        picker.LimitCalendar(start, end);
        picker.Text = value;
        AutomationProperties.SetName(picker, label);
        AddField(label, picker, () => picker.Text);
    }

    private void AddField(string label, FrameworkElement input, Func<string> read)
    {
        input.Margin = new Thickness(0, 0, 0, 8);
        Fields.Children.Add(new Label { Content = label, Target = input });
        Fields.Children.Add(input);
        _firstField ??= input;
        if (input is Control control)
        {
            _controls.Add(control);
        }

        _readFields.Add(read);
    }

    private void SetInputsEnabled(bool enabled)
    {
        foreach (var control in _controls)
        {
            control.IsEnabled = enabled;
        }
    }

    private async void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (_submitting || _uncertainLocked)
        {
            return;
        }

        var snapshot = _readFields.Select(read => read().Trim()).ToArray();
        var error = _validate(snapshot);
        if (error is not null)
        {
            Error.Text = error;
            return;
        }

        Values = snapshot;
        if (_onSubmit is null)
        {
            DialogResult = true;
            return;
        }

        _submitting = true;
        _closeRequestedDuringSubmit = false;
        SetInputsEnabled(false);
        Fields.IsEnabled = false;
        ConfirmButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        Error.Text = "Đang gửi dữ liệu…";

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
            Fields.IsEnabled = false;
            SetInputsEnabled(false);
            ConfirmButton.IsEnabled = false;
            CancelButton.IsEnabled = true;
            Error.Text = result.Message ?? UserFacingError.DefaultUncertainMessage;
            return;
        }

        Fields.IsEnabled = true;
        SetInputsEnabled(true);
        ConfirmButton.IsEnabled = true;
        CancelButton.IsEnabled = true;
        Error.Text = result.Message ?? "Không thể hoàn tất thao tác. Vui lòng kiểm tra lại.";
    }
}
