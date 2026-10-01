using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Authentication;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class ChangePasswordViewModel : BaseViewModel
{
    private readonly IAuthenticationApiClient _apiClient;
    private string _currentPassword = string.Empty;
    private string _newPassword = string.Empty;
    private string _confirmPassword = string.Empty;
    private bool _isBusy;
    private string? _errorMessage;

    public ChangePasswordViewModel(IAuthenticationApiClient apiClient)
    {
        _apiClient = apiClient;
        ChangePasswordCommand = new AsyncRelayCommand(ChangePasswordAsync, CanSubmit);
    }

    public event EventHandler? PasswordChanged;
    public AsyncRelayCommand ChangePasswordCommand { get; }
    public string CurrentPassword { get => _currentPassword; set { if (SetProperty(ref _currentPassword, value)) ChangePasswordCommand.NotifyCanExecuteChanged(); } }
    public string NewPassword { get => _newPassword; set { if (SetProperty(ref _newPassword, value)) ChangePasswordCommand.NotifyCanExecuteChanged(); } }
    public string ConfirmPassword { get => _confirmPassword; set { if (SetProperty(ref _confirmPassword, value)) ChangePasswordCommand.NotifyCanExecuteChanged(); } }
    public bool IsBusy { get => _isBusy; private set { if (SetProperty(ref _isBusy, value)) { OnPropertyChanged(nameof(ButtonText)); ChangePasswordCommand.NotifyCanExecuteChanged(); } } }
    public string ButtonText => IsBusy ? "Đang cập nhật..." : "Đổi mật khẩu";
    public string? ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }

    private bool CanSubmit() => !IsBusy && CurrentPassword.Length >= 8 && NewPassword.Length >= 8 && ConfirmPassword.Length >= 8;

    private async Task ChangePasswordAsync()
    {
        ErrorMessage = null;
        if (NewPassword != ConfirmPassword)
        {
            ErrorMessage = "Mật khẩu mới và xác nhận mật khẩu không khớp.";
            return;
        }

        IsBusy = true;
        try
        {
            await _apiClient.ChangePasswordAsync(new ChangePasswordRequest
            {
                CurrentPassword = CurrentPassword,
                NewPassword = NewPassword,
                ConfirmNewPassword = ConfirmPassword
            });
            PasswordChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (AuthenticationApiException exception) { ErrorMessage = exception.Message; }
        catch (Exception) { ErrorMessage = "Không thể đổi mật khẩu lúc này. Vui lòng thử lại."; }
        finally { IsBusy = false; }
    }
}
