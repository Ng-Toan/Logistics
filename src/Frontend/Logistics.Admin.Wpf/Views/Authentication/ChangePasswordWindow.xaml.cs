using System.Windows;
using Logistics.Admin.Wpf.ViewModels;

namespace Logistics.Admin.Wpf.Views.Authentication;

public partial class ChangePasswordWindow : Window
{
    private readonly ChangePasswordViewModel _viewModel;
    public ChangePasswordWindow(ChangePasswordViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.PasswordChanged += (_, _) => DialogResult = true;
        Loaded += (_, _) => CurrentPasswordBox.Focus();
    }

    private void CurrentPasswordChanged(object sender, RoutedEventArgs e) => _viewModel.CurrentPassword = CurrentPasswordBox.Password;
    private void NewPasswordChanged(object sender, RoutedEventArgs e) => _viewModel.NewPassword = NewPasswordBox.Password;
    private void ConfirmPasswordChanged(object sender, RoutedEventArgs e) => _viewModel.ConfirmPassword = ConfirmPasswordBox.Password;
}
