using System.Windows;
using Logistics.Admin.Wpf.ViewModels;

namespace Logistics.Admin.Wpf.Views.Authentication;

public partial class ChangeTemporaryPasswordWindow : Window
{
    public ChangeTemporaryPasswordWindow(ChangeTemporaryPasswordViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.PasswordChanged += (_, _) => DialogResult = true;
        Loaded += (_, _) => CurrentPasswordBox.Focus();
    }

}
