using Logistics.Admin.Wpf.Services;
using Microsoft.Extensions.Configuration;
using System.IO;

namespace Logistics.Admin.Wpf.Tests;

public sealed class ApiClientConfigurationTests
{
    [Theory]
    [InlineData("https://localhost:7202/")]
    [InlineData("https://api.example.invalid/logistics/")]
    public void Api_endpoint_is_configuration_driven_and_preserves_reverse_proxy_base_path(string url)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Api:BaseUrl"] = url }).Build();
        Assert.Equal(url + "api/auth/me", new Uri(ApiClientConfiguration.BaseAddress(configuration), "api/auth/me").AbsoluteUri);
    }

    [Theory]
    [InlineData("file:///C:/config")]
    [InlineData("https://user:credential@example.invalid/")]
    [InlineData("https://api.example.invalid/?token=synthetic")]
    [InlineData("not-a-url")]
    public void Credential_urls_and_non_http_endpoints_are_rejected(string url)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Api:BaseUrl"] = url }).Build();
        Assert.Throws<InvalidOperationException>(() => ApiClientConfiguration.BaseAddress(configuration));
    }

    [Fact]
    public void Standard_environment_override_replaces_json_without_machine_specific_code()
    {
        const string key = "LOGISTICS_Api__BaseUrl";
        var previous = Environment.GetEnvironmentVariable(key);
        var directory = Path.Combine(Path.GetTempPath(), "logistics-wpf-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "appsettings.json"), "{\"Api\":{\"BaseUrl\":\"https://localhost:7202/\"}}");
            Environment.SetEnvironmentVariable(key, "https://staging.example.invalid/logistics/");
            var configuration = ApiClientConfiguration.Load(directory);
            using var lifetime = configuration as IDisposable;
            Assert.Equal("https://staging.example.invalid/logistics/", ApiClientConfiguration.BaseAddress(configuration).AbsoluteUri);
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, previous);
            Assert.Equal(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), Path.GetDirectoryName(directory), StringComparer.OrdinalIgnoreCase);
            Directory.Delete(directory, true);
        }
    }
}
