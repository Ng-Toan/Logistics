using System.Windows;

namespace Logistics.Admin.Wpf.Views.Drivers;

public partial class DriverCredentialsWindow : Window
{
    public DriverCredentialsWindow(
        string driverCode,
        string username,
        string temporaryPassword,
        string header = "Tạo tài khoản thành công",
        string description = "Gửi thông tin đăng nhập cho Driver qua kênh ngoài. Mật khẩu tạm có hiệu lực theo cấu hình hệ thống tại lúc cấp.",
        string title = "Tài khoản Driver")
    {
        InitializeComponent();
        Title = title;
        HeaderText.Text = header;
        DescriptionText.Text = description;
        DriverCodeBox.Text = driverCode;
        UsernameBox.Text = username;
        TemporaryPasswordBox.Text = temporaryPassword;
    }

    private void CopyUsername_Click(object sender, RoutedEventArgs e) => Copy(UsernameBox.Text, "Đã sao chép username.");

    private void CopyPassword_Click(object sender, RoutedEventArgs e) => Copy(TemporaryPasswordBox.Text, "Đã sao chép mật khẩu tạm.");

    private void CopyBoth_Click(object sender, RoutedEventArgs e) =>
        Copy($"Username: {UsernameBox.Text}{Environment.NewLine}Mật khẩu tạm: {TemporaryPasswordBox.Text}", "Đã sao chép username và mật khẩu tạm.");

    private void Copy(string value, string successMessage)
    {
        try
        {
            Clipboard.SetText(value);
            StatusText.Text = successMessage;
        }
        catch (Exception)
        {
            StatusText.Text = "Không thể sao chép. Hãy chọn và sao chép thông tin thủ công.";
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
