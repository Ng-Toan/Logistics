using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Staff;

namespace Logistics.Admin.Wpf.Views.Staff;

internal sealed record PendingStaffUncertainty(
    long? AccountId,
    string Operation,
    string? ExpectedUsername,
    long PriorRowVersion,
    long PriorProfileRowVersion,
    StaffProfileInput? SubmittedProfile);

public partial class StaffEditorWindow : Window
{
    private static readonly Brush DefaultBorderBrush = CreateFrozenBrush("#CBD5E1");
    private static readonly Brush ErrorBorderBrush = CreateFrozenBrush("#D92D20");
    private static readonly Brush MutedTextBrush = CreateFrozenBrush("#475569");

    private static Brush CreateFrozenBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private readonly StaffAccountsApiClient api;
    private readonly StaffAccountResponse? original;
    private bool busy;
    private bool uncertainLocked;
    private bool closeRequestedDuringSubmit;
    private bool syncingPassword;
    private bool passwordVisible;

    internal PendingStaffUncertainty? UncertainWrite { get; private set; }
    internal bool CloseRequestedDuringSubmit => closeRequestedDuringSubmit;

    public StaffEditorWindow(StaffAccountsApiClient api, StaffAccountResponse? original = null)
    {
        InitializeComponent();
        this.api = api;
        this.original = original;
        if (original is not null)
        {
            Title = "Cập nhật hồ sơ nhân viên";
            HeaderTitle.Text = "Cập nhật hồ sơ nhân viên";
            HeaderSubtitle.Text = $"Chỉnh sửa hồ sơ cho tài khoản {original.Username} ({original.StaffCode ?? "chưa có mã NV"}).";
            AccountCard.Visibility = Visibility.Collapsed;
            Username.Text = original.Username;
            Username.IsReadOnly = true;
            PasswordPanel.Visibility = Visibility.Collapsed;
            FullName.Text = original.FullName ?? string.Empty;
            Phone.Text = original.Phone ?? string.Empty;
            Email.Text = original.Email ?? string.Empty;
            Department.Text = original.Department ?? string.Empty;
            JobTitle.Text = original.JobTitle ?? string.Empty;
            Height = 520;
        }
        Closing += (_, e) =>
        {
            if (!busy)
            {
                return;
            }

            e.Cancel = true;
            closeRequestedDuringSubmit = true;
            Feedback.Foreground = MutedTextBrush;
            Feedback.Text = "Đang lưu hồ sơ lên máy chủ, vui lòng chờ kết quả…";
        };
    }

    private string CurrentPassword => passwordVisible ? TemporaryPasswordVisible.Text : TemporaryPassword.Password;

    private void TogglePassword_Click(object sender, RoutedEventArgs e)
    {
        passwordVisible = !passwordVisible;
        syncingPassword = true;
        try
        {
            if (passwordVisible)
            {
                TemporaryPasswordVisible.Text = TemporaryPassword.Password;
                TemporaryPassword.Visibility = Visibility.Collapsed;
                TemporaryPasswordVisible.Visibility = Visibility.Visible;
                TogglePasswordButton.Content = "Ẩn";
                TogglePasswordButton.Tag = "EyeOff24";
                TemporaryPasswordVisible.Focus();
                TemporaryPasswordVisible.CaretIndex = TemporaryPasswordVisible.Text.Length;
            }
            else
            {
                TemporaryPassword.Password = TemporaryPasswordVisible.Text;
                TemporaryPasswordVisible.Visibility = Visibility.Collapsed;
                TemporaryPassword.Visibility = Visibility.Visible;
                TogglePasswordButton.Content = "Hiện";
                TogglePasswordButton.Tag = "Eye24";
                TemporaryPassword.Focus();
            }
        }
        finally { syncingPassword = false; }
    }

    private void Password_Changed(object sender, RoutedEventArgs e)
    {
        if (syncingPassword) return;
        ClearError(TemporaryPassword, PasswordError);
        ClearError(TemporaryPasswordVisible, PasswordError);
        Feedback.Text = string.Empty;
    }

    private void VisiblePassword_Changed(object sender, TextChangedEventArgs e)
    {
        if (syncingPassword) return;
        syncingPassword = true;
        try { TemporaryPassword.Password = TemporaryPasswordVisible.Text; }
        finally { syncingPassword = false; }
        ClearError(TemporaryPassword, PasswordError);
        ClearError(TemporaryPasswordVisible, PasswordError);
        Feedback.Text = string.Empty;
    }

    private void Field_Changed(object sender, TextChangedEventArgs e)
    {
        if (sender == Username) ClearError(Username, UsernameError);
        else if (sender == FullName) ClearError(FullName, FullNameError);
        else if (sender == Phone) ClearError(Phone, PhoneError);
        else if (sender == Email) ClearError(Email, EmailError);
        else if (sender == Department) ClearError(Department, DepartmentError);
        else if (sender == JobTitle) ClearError(JobTitle, JobTitleError);
        Feedback.Text = string.Empty;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (!busy) Close();
    }

    internal bool ValidateInputs(out string normalizedUsername, out string temporaryPassword, out StaffProfileInput? normalizedProfile)
    {
        normalizedUsername = string.Empty;
        temporaryPassword = CurrentPassword;
        normalizedProfile = null;
        ClearAllErrors();

        Control? firstInvalid = null;
        if (original is null)
        {
            if (StaffInputValidation.ValidateUsername(Username.Text, out normalizedUsername) is { } userErr)
            {
                var ctrl = SetError(Username, UsernameError, userErr);
                firstInvalid ??= ctrl;
            }
            if (StaffInputValidation.ValidateTemporaryPassword(temporaryPassword) is { } passErr)
            {
                var target = passwordVisible ? (Control)TemporaryPasswordVisible : TemporaryPassword;
                SetError(TemporaryPassword, PasswordError, passErr);
                SetError(TemporaryPasswordVisible, PasswordError, passErr);
                firstInvalid ??= target;
            }
        }

        var profileCheck = StaffInputValidation.ValidateProfile(new StaffProfileInput(
            FullName.Text, Phone.Text, Email.Text, Department.Text, JobTitle.Text));

        if (profileCheck.Errors.TryGetValue(nameof(StaffProfileInput.FullName), out var nameErr))
        {
            var ctrl = SetError(FullName, FullNameError, nameErr);
            firstInvalid ??= ctrl;
        }
        if (profileCheck.Errors.TryGetValue(nameof(StaffProfileInput.Phone), out var phoneErr))
        {
            var ctrl = SetError(Phone, PhoneError, phoneErr);
            firstInvalid ??= ctrl;
        }
        if (profileCheck.Errors.TryGetValue(nameof(StaffProfileInput.Email), out var emailErr))
        {
            var ctrl = SetError(Email, EmailError, emailErr);
            firstInvalid ??= ctrl;
        }
        if (profileCheck.Errors.TryGetValue(nameof(StaffProfileInput.Department), out var deptErr))
        {
            var ctrl = SetError(Department, DepartmentError, deptErr);
            firstInvalid ??= ctrl;
        }
        if (profileCheck.Errors.TryGetValue(nameof(StaffProfileInput.JobTitle), out var titleErr))
        {
            var ctrl = SetError(JobTitle, JobTitleError, titleErr);
            firstInvalid ??= ctrl;
        }

        if (firstInvalid is not null)
        {
            Feedback.Text = "Vui lòng kiểm tra lại các trường đánh dấu đỏ.";
            firstInvalid.Focus();
            return false;
        }

        normalizedProfile = profileCheck.NormalizedProfile;
        return normalizedProfile is not null;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (busy || uncertainLocked) return;
        if (!ValidateInputs(out var normalizedUsername, out var temporaryPassword, out var profile))
            return;

        var submittedProfile = profile!;
        busy = true;
        closeRequestedDuringSubmit = false;
        Fields.IsEnabled = SaveButton.IsEnabled = CancelButton.IsEnabled = false;
        Feedback.Foreground = MutedTextBrush;
        Feedback.Text = "Đang lưu hồ sơ…";
        try
        {
            if (original is null)
            {
                var created = await api.CreateAsync(new(normalizedUsername, temporaryPassword, submittedProfile));
                new StaffCredentialsWindow(created.Username, temporaryPassword) { Owner = this }.ShowDialog();
            }
            else
            {
                await api.UpdateAsync(original.AccountId, new(original.ProfileRowVersion, submittedProfile));
            }
            TemporaryPassword.Clear();
            TemporaryPasswordVisible.Clear();
            busy = false;
            DialogResult = true;
        }
        catch (AuthenticationApiException error) when (error.OutcomeUnknown)
        {
            uncertainLocked = true;
            UncertainWrite = original is null
                ? new PendingStaffUncertainty(null, "create", normalizedUsername, 0, 0, submittedProfile)
                : new PendingStaffUncertainty(original.AccountId, "update", original.Username, original.RowVersion, original.ProfileRowVersion, submittedProfile);
            Feedback.Foreground = ErrorBorderBrush;
            Feedback.Text = original is null
                ? "Chưa xác định được kết quả tạo tài khoản (nếu đã tạo, mật khẩu tạm không thể xem lại). Hãy bấm Làm mới ở danh sách để kiểm tra."
                : "Chưa xác định được kết quả lưu hồ sơ. Dữ liệu đang nhập được giữ lại; hãy đóng hộp thoại và bấm Làm mới để đối chiếu.";
        }
        catch (AuthenticationApiException error)
        {
            Feedback.Foreground = ErrorBorderBrush;
            Feedback.Text = UserFacingError.Format(error, "Không thể lưu hồ sơ nhân viên.");
        }
        catch (Exception error)
        {
            uncertainLocked = true;
            UncertainWrite = original is null
                ? new PendingStaffUncertainty(null, "create", normalizedUsername, 0, 0, submittedProfile)
                : new PendingStaffUncertainty(original.AccountId, "update", original.Username, original.RowVersion, original.ProfileRowVersion, submittedProfile);
            Feedback.Foreground = ErrorBorderBrush;
            Feedback.Text = UserFacingError.Format(error, "Chưa xác nhận được kết quả lưu. Hãy tải lại danh sách trước khi thử tiếp.");
        }
        finally
        {
            busy = false;
            Fields.IsEnabled = !uncertainLocked;
            SaveButton.IsEnabled = !uncertainLocked;
            CancelButton.IsEnabled = true;
        }
    }

    private void ClearAllErrors()
    {
        ClearError(Username, UsernameError);
        ClearError(TemporaryPassword, PasswordError);
        ClearError(TemporaryPasswordVisible, PasswordError);
        ClearError(FullName, FullNameError);
        ClearError(Phone, PhoneError);
        ClearError(Email, EmailError);
        ClearError(Department, DepartmentError);
        ClearError(JobTitle, JobTitleError);
        Feedback.Text = string.Empty;
        Feedback.Foreground = ErrorBorderBrush;
    }

    private static Control SetError(Control input, TextBlock errorLabel, string message)
    {
        input.BorderBrush = ErrorBorderBrush;
        input.BorderThickness = new Thickness(1.5);
        errorLabel.Text = message;
        return input;
    }

    private static void ClearError(Control input, TextBlock errorLabel)
    {
        input.BorderBrush = DefaultBorderBrush;
        input.BorderThickness = new Thickness(1);
        errorLabel.Text = string.Empty;
    }
}
