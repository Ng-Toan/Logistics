using Microsoft.Extensions.Configuration;

namespace Logistics.Admin.Wpf.Services;

public static class ApiClientConfiguration
{
    public static IConfigurationRoot Load(string directory) => new ConfigurationBuilder()
        .SetBasePath(directory)
        .AddJsonFile("appsettings.json", optional: false)
        .AddEnvironmentVariables(prefix: "LOGISTICS_")
        .Build();

    public static Uri BaseAddress(IConfiguration configuration)
    {
        if (!Uri.TryCreate(configuration["Api:BaseUrl"], UriKind.Absolute, out var address)
            || address.Scheme is not ("http" or "https")
            || address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0)
            throw new InvalidOperationException("Cấu hình Api:BaseUrl không hợp lệ.");
        return address;
    }
}
