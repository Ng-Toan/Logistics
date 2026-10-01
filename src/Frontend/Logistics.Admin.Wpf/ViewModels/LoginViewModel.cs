using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Authentication;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class LoginViewModel : BaseViewModel
{
    private readonly IAuthenticationApiClient _apiClient;
    private readonly IAuthenticationSession _session;
    private readonly IUserPreferences _preferences;
    private string _username;
    private string _password = string.Empty;
    private bool _rememberUsername;
    private bool _isBusy;
    private string? _errorMessage;

    public LoginViewModel(IAuthenticationApiClient apiClient, IAuthenticationSession session, IUserPreferences preferences)
    {
        _apiClient = apiClient;
        _session = session;
        _preferences = preferences;
        _username = preferences.RememberedUsername ?? string.Empty;
        _rememberUsername = !string.IsNullOrWhiteSpace(_username);
        LoginCommand = new AsyncRelayCommand(LoginAsync, CanLogin);
    }

    public event EventHandler<bool>? AuthenticationCompleted;
    public AsyncRelayCommand LoginCommand { get; }

    public string Username
    {
        get => _username;
        set { if (SetProperty(ref _username, value)) LoginCommand.NotifyCanExecuteChanged(); }
    }

    public string Password
    {
        get => _password;
        set { if (SetProperty(ref _password, value)) LoginCommand.NotifyCanExecuteChanged(); }
    }

    public bool RememberUsername
    {
        get => _rememberUsername;
        set => SetProperty(ref _rememberUsername, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(LoginButtonText));
                LoginCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string LoginButtonText => IsBusy ? "Đang đăng nhập..." : "Đăng nhập";
    public string? ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }

    private bool CanLogin() => !IsBusy && !string.IsNullOrWhiteSpace(Username) && Password.Length >= 8;

    private async Task LoginAsync()
    {
        IsBusy = true;
        ErrorMessage = null;
        _session.Clear();
        try
        {
            var response = await _apiClient.LoginAdminAsync(new LoginRequest
            {
                Username = Username.Trim(),
                Password = Password,
                DeviceName = $"Logistics Admin WPF - {Environment.MachineName}"
            });

            _session.Set(response);
            _preferences.SaveUsername(RememberUsername ? Username : null);

            if (response.MustChangePassword)
            {
                AuthenticationCompleted?.Invoke(this, true);
                return;
            }

            await VerifyAdminSessionAsync();
            AuthenticationCompleted?.Invoke(this, false);
        }
        catch (AuthenticationApiException exception)
        {
            _session.Clear();
            ErrorMessage = exception.Message;
        }
        catch (Exception)
        {
            _session.Clear();
            ErrorMessage = "Không thể đăng nhập lúc này. Vui lòng thử lại.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task VerifyAdminSessionAsync()
    {
        var user = await _apiClient.GetCurrentUserAsync();
        if (!string.Equals(user.Role, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            throw new AuthenticationApiException("Tài khoản này không có quyền truy cập ứng dụng Admin.");
        }
        if (user.MustChangePassword)
        {
            throw new AuthenticationApiException("Tài khoản phải đổi mật khẩu trước khi sử dụng ứng dụng.");
        }
        _session.Update(user);
    }
}
