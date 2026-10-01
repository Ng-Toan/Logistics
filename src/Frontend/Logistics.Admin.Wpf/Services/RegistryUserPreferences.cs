using Microsoft.Win32;

namespace Logistics.Admin.Wpf.Services;

internal sealed class RegistryUserPreferences : IUserPreferences
{
    private const string KeyPath = @"Software\Logistics\AdminWpf";
    private const string UsernameValue = "RememberedUsername";

    public string? RememberedUsername
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return key?.GetValue(UsernameValue) as string;
        }
    }

    public void SaveUsername(string? username)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
        if (string.IsNullOrWhiteSpace(username))
        {
            key.DeleteValue(UsernameValue, throwOnMissingValue: false);
        }
        else
        {
            key.SetValue(UsernameValue, username.Trim(), RegistryValueKind.String);
        }
    }
}
