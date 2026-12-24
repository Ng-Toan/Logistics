using System.Windows;
using Logistics.Admin.Wpf.ViewModels;

namespace Logistics.Admin.Wpf.Views.Authentication;

public partial class ChangePasswordWindow : Window
{
    public ChangePasswordWindow(ChangePasswordViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.PasswordChanged += (_, _) => DialogResult = true;
        Loaded += (_, _) => CurrentPasswordBox.Focus();
    }

}
