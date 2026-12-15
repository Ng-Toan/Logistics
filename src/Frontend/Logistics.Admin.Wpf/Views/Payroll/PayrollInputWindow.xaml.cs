using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Logistics.Admin.Wpf.Views.Requests;

namespace Logistics.Admin.Wpf.Views.Payroll;

public partial class PayrollInputWindow : Window
{
    private readonly List<Func<string>> _readFields = [];
    private readonly Func<string[], string?> _validate;
    private FrameworkElement? _firstField;
    internal string[] Values { get; private set; } = [];

    internal PayrollInputWindow(string title, string hint, IEnumerable<(string Label, string Value)> fields,
        Func<string[], string?> validate)
    {
        InitializeComponent();
        Title = title;
        HintText.Text = hint;
        _validate = validate;
        foreach (var (label, value) in fields)
            AddTextField(label, value);

        Loaded += (_, _) =>
        {
            if (_firstField?.Focus() == false)
                _firstField.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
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
        _readFields.Add(read);
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        Values = _readFields.Select(read => read().Trim()).ToArray();
        var error = _validate(Values);
        if (error is not null) { Error.Text = error; return; }
        DialogResult = true;
    }
}
