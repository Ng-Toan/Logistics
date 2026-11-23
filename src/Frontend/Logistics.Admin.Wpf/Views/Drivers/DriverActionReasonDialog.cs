using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Logistics.Admin.Wpf.Views.Drivers;

internal sealed class DriverActionReasonDialog : Window
{
    public DriverActionReasonDialog(string title, int maxLength = 500)
    {
        Title = title;
        Width = 480;
        Height = 240;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var reasonBox = new TextBox { Height = 72, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true };
        var error = new TextBlock { Foreground = Brushes.Firebrick, Margin = new Thickness(0, 8, 0, 0) };
        var save = new Button { Content = "Xác nhận", Padding = new Thickness(16, 7, 16, 7), IsDefault = true };
        save.Click += (_, _) =>
        {
            var value = reasonBox.Text.Trim();
            if (value.Length < 1 || value.Length > maxLength)
            {
                error.Text = $"Vui lòng nhập lý do, tối đa {maxLength} ký tự.";
                return;
            }
            Reason = value;
            DialogResult = true;
        };
        var cancel = new Button { Content = "Hủy", Padding = new Thickness(16, 7, 16, 7), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);

        var content = new StackPanel { Margin = new Thickness(20) };
        content.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        content.Children.Add(reasonBox);
        content.Children.Add(error);
        content.Children.Add(buttons);
        Content = content;
    }

    public string? Reason { get; private set; }
}
