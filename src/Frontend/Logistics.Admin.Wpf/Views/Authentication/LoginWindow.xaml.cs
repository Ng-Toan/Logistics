using System.Windows;
using Logistics.Admin.Wpf.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Authentication;

public partial class LoginWindow : Window
{
    private readonly LoginViewModel _viewModel;

    public LoginWindow(LoginViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.AuthenticationCompleted += AuthenticationCompleted;
        Loaded += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(viewModel.Username)) UsernameBox.Focus();
            else PasswordBox.Focus();
        };
    }

    private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e) =>
        _viewModel.Password = PasswordBox.Password;

    private void ShowPasswordToggle_Unchecked(object sender, RoutedEventArgs e) =>
        PasswordBox.Password = _viewModel.Password;

    private void AuthenticationCompleted(object? sender, bool requiresPasswordChange)
    {
        if (requiresPasswordChange)
        {
            var dialog = App.Services.GetRequiredService<ChangeTemporaryPasswordWindow>();
            dialog.Owner = this;
            if (dialog.ShowDialog() != true) return;
        }

        var mainWindow = App.Services.GetRequiredService<MainWindow>();
        Application.Current.MainWindow = mainWindow;
        mainWindow.Show();
        Close();
    }
}
