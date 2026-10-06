using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Logistics.Contracts.Drivers;

namespace Logistics.Admin.Wpf.Views.Drivers;

public partial class DriverEditorWindow : Window
{
    private readonly DriverDetailResponse? _driver;
    private readonly IReadOnlyList<VehicleTypeOptionResponse> _vehicleTypes;

    public DriverEditorWindow(IReadOnlyList<VehicleTypeOptionResponse> vehicleTypes, DriverDetailResponse? driver)
    {
        InitializeComponent();
        _vehicleTypes = vehicleTypes;
        _driver = driver;
        VehicleTypeBox.ItemsSource = vehicleTypes;
        VehicleTypeBox.SelectedValuePath = nameof(VehicleTypeOptionResponse.Id);
        if (driver is null)
        {
            HeaderText.Text = "Tạo Driver và tài khoản";
            EmailBox.TextChanged += (_, _) => UsernameBox.Text = EmailBox.Text.Trim();
            GenerateTemporaryPassword();
        }
        else
        {
            HeaderText.Text = $"Cập nhật {driver.DriverCode}";
            UsernameLabel.Text = "Username đăng nhập (giữ nguyên khi sửa email)";
            PasswordPanel.Visibility = Visibility.Collapsed;
            UsernameBox.Text = driver.Username;
            FullNameBox.Text = driver.FullName;
            PhoneBox.Text = driver.Phone;
            EmailBox.Text = driver.Email ?? string.Empty;
            LicenseBox.Text = driver.LicenseNumber;
            LicenseExpiryBox.Text = driver.LicenseExpiresAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            VehicleTypeBox.SelectedValue = driver.VehicleTypeId;
            foreach (ComboBoxItem item in EmploymentBox.Items)
                if (string.Equals(item.Tag?.ToString() ?? item.Content?.ToString(), driver.EmploymentStatus, StringComparison.OrdinalIgnoreCase)) EmploymentBox.SelectedItem = item;
        }
    }

    public string TemporaryPassword => PasswordBox.Text;
    public CreateDriverRequest? CreateRequest { get; private set; }
    public UpdateDriverRequest? UpdateRequest { get; private set; }

    private void GeneratePassword_Click(object sender, RoutedEventArgs e) => GenerateTemporaryPassword();

    private void GenerateTemporaryPassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@$%";
        PasswordBox.Text = string.Concat(RandomNumberGenerator.GetBytes(20).Select(value => alphabet[value % alphabet.Length]));
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var errors = new List<string>();
        var fullName = FullNameBox.Text.Trim();
        var phone = PhoneBox.Text.Trim();
        var email = EmailBox.Text.Trim();
        var license = LicenseBox.Text.Trim();
        if (fullName.Length is < 2 or > 200) errors.Add("Họ tên cần từ 2 đến 200 ký tự.");
        if (!Regex.IsMatch(phone, @"^\+?[0-9]{9,15}$")) errors.Add("Điện thoại cần có 9–15 chữ số.");
        if (email.Length == 0 || email.Length > 255 || !MailAddress.TryCreate(email, out var addr)
            || !string.Equals(addr.Address, email, StringComparison.OrdinalIgnoreCase))
            errors.Add("Email liên lạc là bắt buộc, phải đúng định dạng và tối đa 255 ký tự.");
        if (_driver is null && email.Length > 100)
            errors.Add("Email dùng làm username khi tạo Driver nên tối đa 100 ký tự.");
        if (license.Length is < 1 or > 50) errors.Add("Số giấy phép lái xe không hợp lệ (tối đa 50 ký tự).");
        if (!DateOnly.TryParseExact(LicenseExpiryBox.Text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry)) errors.Add("Ngày hết hạn cần theo định dạng yyyy-MM-dd.");
        if (_driver is null && string.IsNullOrWhiteSpace(PasswordBox.Text)) errors.Add("Mật khẩu tạm không hợp lệ.");
        if (errors.Count > 0) { ValidationText.Text = string.Join("\n", errors); return; }

        var vehicleTypeId = VehicleTypeBox.SelectedValue is long id ? id : (long?)null;
        if (_driver is null)
            CreateRequest = new CreateDriverRequest
            {
                TemporaryPassword = PasswordBox.Text,
                FullName = fullName, Phone = phone, Email = email,
                LicenseNumber = license, LicenseExpiresAt = expiry, VehicleTypeId = vehicleTypeId,
                HiredAt = DateOnly.FromDateTime(DateTime.Today)
            };
        else
        {
            var selectedEmployment = EmploymentBox.SelectedItem as ComboBoxItem;
            var employment = selectedEmployment?.Tag?.ToString() ?? selectedEmployment?.Content?.ToString() ?? "ACTIVE";
            UpdateRequest = new UpdateDriverRequest
            {
                FullName = fullName, Phone = phone, Email = email,
                LicenseNumber = license, LicenseExpiresAt = expiry, VehicleTypeId = vehicleTypeId,
                EmploymentStatus = employment, HiredAt = _driver.HiredAt
            };
        }
        DialogResult = true;
    }
}
