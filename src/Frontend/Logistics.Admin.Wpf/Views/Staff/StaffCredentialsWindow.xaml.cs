using System.Windows;
using System.Windows.Media;

namespace Logistics.Admin.Wpf.Views.Staff;

public partial class StaffCredentialsWindow : Window
{
    private bool visible;

    public StaffCredentialsWindow(string username, string password)
    {
        InitializeComponent();
        Identity.Text = username;
        Password.Password = password;
        PasswordVisible.Text = password;
        Closed += (_, _) =>
        {
            Password.Clear();
            PasswordVisible.Clear();
        };
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        visible = !visible;
        Password.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        PasswordVisible.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ToggleButton.Content = visible ? "Ẩn" : "Hiện";
        ToggleButton.Tag = visible ? "EyeOff24" : "Eye24";
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(Password.Password);
            Feedback.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#047857"));
            Feedback.Text = "Đã sao chép!";
        }
        catch (Exception)
        {
            Feedback.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#B42318"));
            Feedback.Text = "Chưa sao chép được. Hãy bấm Hiện để sao chép thủ công.";
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
