using System.Windows;
using Logistics.Admin.Wpf.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using FluentTextBox = global::Wpf.Ui.Controls.TextBox;
using FluentPasswordBox = global::Wpf.Ui.Controls.PasswordBox;

namespace Logistics.Admin.Wpf.Views.Authentication;

public partial class LoginWindow : Window
{
    public LoginWindow(LoginViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.AuthenticationCompleted += AuthenticationCompleted;
        Loaded += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(viewModel.Username))
                LoginFields.Children.OfType<FluentTextBox>().FirstOrDefault()?.Focus();
            else
                LoginFields.Children.OfType<FluentPasswordBox>().FirstOrDefault()?.Focus();
        };
    }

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
