using System.Windows;

namespace Logistics.Admin.Wpf
{
    public partial class MainWindow
    {
        private void OpenProfile_Click(
            object sender,
            RoutedEventArgs e)
        {
            ProfileOverlay.Visibility =
                Visibility.Visible;
        }

        private void CloseProfile_Click(
            object sender,
            RoutedEventArgs e)
        {
            ProfileOverlay.Visibility =
                Visibility.Collapsed;
        }

        private void DemoLogout_Click(
            object sender,
            RoutedEventArgs e)
        {
            MessageBox.Show(
                "Đây là đăng xuất thử. Khi nối Authentication thật, hệ thống sẽ xóa phiên và quay về màn hình đăng nhập.",
                "Đăng xuất",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        private void ChangePassword_Click(
            object sender,
            RoutedEventArgs e)
        {
            MessageBox.Show(
                "Chức năng đổi mật khẩu hiện đang ở chế độ demo.",
                "Đổi mật khẩu",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }
}
