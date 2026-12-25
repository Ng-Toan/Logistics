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

        private async void Logout_Click(
            object sender,
            RoutedEventArgs e)
        {
            var refreshToken = _authenticationSession.RefreshToken;
            ClearAiAssistant();
            DeactivateAuditLogView(clearSessionData: true);
            StopStaffWorkspace();
            try
            {
                if (!string.IsNullOrWhiteSpace(refreshToken))
                {
                    await _authenticationApiClient.LogoutAsync(refreshToken);
                }
            }
            catch (Services.AuthenticationApiException exception)
            {
                MessageBox.Show(
                    $"Không thể xác nhận đăng xuất với máy chủ: {exception.Message}\nPhiên trên máy này vẫn sẽ được xóa.",
                    "Đăng xuất",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            finally
            {
                StopStaffWorkspace();
            _authenticationSession.Clear();
                OpenLoginAndClose();
            }
        }

        private void ChangePassword_Click(
            object sender,
            RoutedEventArgs e)
        {
            var dialog = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                .GetRequiredService<Views.Authentication.ChangePasswordWindow>(App.Services);
            dialog.Owner = this;
            if (dialog.ShowDialog() != true) return;

            StopStaffWorkspace();
            DeactivateAuditLogView(clearSessionData: true);
            _authenticationSession.Clear();
            MessageBox.Show(
                "Mật khẩu đã được thay đổi. Vui lòng đăng nhập lại.",
                "Đổi mật khẩu",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            OpenLoginAndClose();
        }

        private void OpenLoginAndClose()
        {
            ClearAiAssistant();
            DeactivateAuditLogView(clearSessionData: true);
            StopStaffWorkspace();
            if (Application.Current?.MainWindow != this) return;
            ProfileOverlay.Visibility = Visibility.Collapsed;
            MainContent.Content = null;
            var loginWindow = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                .GetRequiredService<Views.Authentication.LoginWindow>(App.Services);
            Application.Current.MainWindow = loginWindow;
            loginWindow.Show();
            Close();
        }
    }
}
