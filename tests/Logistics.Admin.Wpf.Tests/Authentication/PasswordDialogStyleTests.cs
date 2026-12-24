using System.Windows;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Authentication;
using PasswordBox = global::Wpf.Ui.Controls.PasswordBox;

namespace Logistics.Admin.Wpf.Tests;

public sealed class PasswordDialogStyleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PasswordDialogsKeepRevealAndUpdateTheViewModel(bool temporary) => TripPlanningWorkflowTests.Sta(async () =>
    {
        var normal = new ChangePasswordViewModel(null!);
        var firstLogin = new ChangeTemporaryPasswordViewModel(null!, null!);
        Window dialog = temporary ? new ChangeTemporaryPasswordWindow(firstLogin) : new ChangePasswordWindow(normal);
        try
        {
            dialog.Opacity = 0;
            dialog.ShowActivated = false;
            dialog.ShowInTaskbar = false;
            dialog.Show();
            await RedeliveryWorkflowTests.Idle();

            foreach (var name in new[] { "CurrentPasswordBox", "NewPasswordBox", "ConfirmPasswordBox" })
            {
                var box = Assert.IsAssignableFrom<PasswordBox>(dialog.FindName(name));
                Assert.True(box.RevealButtonEnabled);
                Assert.False(box.ClearButtonEnabled);
                box.SetCurrentValue(PasswordBox.PasswordProperty, "fixture-input-123");
            }
            await RedeliveryWorkflowTests.Idle();

            var passwords = temporary
                ? new[] { firstLogin.CurrentPassword, firstLogin.NewPassword, firstLogin.ConfirmPassword }
                : new[] { normal.CurrentPassword, normal.NewPassword, normal.ConfirmPassword };
            Assert.All(passwords, value => Assert.Equal("fixture-input-123", value));
        }
        finally
        {
            dialog.Close();
        }
    });
}
