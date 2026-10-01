namespace Logistics.Admin.Wpf.Services;

public interface IUserPreferences
{
    string? RememberedUsername { get; }
    void SaveUsername(string? username);
}
