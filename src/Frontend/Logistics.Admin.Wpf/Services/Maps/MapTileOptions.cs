using Microsoft.Extensions.Configuration;
using System.Text.Json.Serialization;
using System.IO;

namespace Logistics.Admin.Wpf.Services.Maps;

public sealed record MapTileOptions(string UrlTemplate, string UserAgent,
    string AttributionText, string AttributionUrl, int MaxZoom)
{
    public const string Origin = "https://logistics-map.test";
    [JsonIgnore]
    public string ApiKey { get; init; } = "";
    [JsonIgnore]
    public bool RequiresApiKey => UrlTemplate.Contains("{apiKey}", StringComparison.Ordinal);
    public IReadOnlyList<MapAttribution> AdditionalAttributions { get; init; } = [];
    public IReadOnlyList<MapAttribution> Attributions =>
        [new(AttributionText, AttributionUrl), .. AdditionalAttributions];

    // Records normally print every property; never include credentials or request URLs.
    public override string ToString() => "MapTileOptions (credentials and URLs omitted)";

    public static MapTileOptions LoadFromDirectory(string directory)
    {
        try
        {
            var builder = new ConfigurationBuilder().SetBasePath(directory)
                .AddJsonFile("mapsettings.json", optional: false);
            using (var common = (ConfigurationRoot)builder.Build())
                if (!string.IsNullOrEmpty(common["MapTiles:ApiKey"]))
                    throw new InvalidOperationException("Key must be local.");
            using var configuration = (ConfigurationRoot)builder.AddJsonFile("mapsettings.local.json", optional: true).Build();
            return FromConfiguration(configuration);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or FormatException or InvalidOperationException or UnauthorizedAccessException)
        {
            // JSON parser/provider exceptions may contain portions of a credential-bearing file.
            throw new InvalidOperationException("Không đọc được cấu hình MapTiles. Kiểm tra JSON và đặt API key riêng trong mapsettings.local.json.");
        }
    }

    public static MapTileOptions FromConfiguration(IConfiguration configuration)
    {
        var options = new MapTileOptions(
            configuration["MapTiles:UrlTemplate"] ?? "",
            configuration["MapTiles:UserAgent"] ?? "",
            configuration["MapTiles:AttributionText"] ?? "",
            configuration["MapTiles:AttributionUrl"] ?? "",
            int.TryParse(configuration["MapTiles:MaxZoom"], out var zoom) ? zoom : 0)
        {
            ApiKey = configuration["MapTiles:ApiKey"] ?? "",
            AdditionalAttributions = configuration.GetSection("MapTiles:AdditionalAttributions").GetChildren()
                .Select(item => new MapAttribution(item["Text"] ?? "", item["Url"] ?? "")).ToArray()
        };
        options.Validate();
        return options;
    }

    public void Validate()
    {
        var sample = UrlTemplate.Replace("{z}", "12").Replace("{x}", "1").Replace("{y}", "1").Replace("{apiKey}", "validation-only");
        if (!UrlTemplate.Contains("{z}") || !UrlTemplate.Contains("{x}") || !UrlTemplate.Contains("{y}")
            || !Uri.TryCreate(sample, UriKind.Absolute, out var tile) || tile.Scheme != "https"
            || sample.Contains('{') || sample.Contains('}') || !string.IsNullOrEmpty(tile.UserInfo)
            || !Uri.TryCreate(AttributionUrl, UriKind.Absolute, out var attribution) || attribution.Scheme != "https"
            || string.IsNullOrWhiteSpace(AttributionText) || !UserAgent.StartsWith("Logistics-", StringComparison.Ordinal)
            || UserAgent.Any(char.IsControl) || MaxZoom is < 12 or > 22)
            throw new InvalidOperationException("Cấu hình MapTiles không hợp lệ (HTTPS, z/x/y, attribution và nhận diện Logistics bắt buộc).");
        if (Attributions.Any(item => string.IsNullOrWhiteSpace(item.Text)
            || !Uri.TryCreate(item.Url, UriKind.Absolute, out var link) || link.Scheme != "https" || !string.IsNullOrEmpty(link.UserInfo))
            || ApiKey.Any(char.IsControl))
            throw new InvalidOperationException("Cấu hình attribution hoặc API key local không hợp lệ.");
        var queryStart = UrlTemplate.IndexOf('?');
        var query = queryStart >= 0 ? UrlTemplate[(queryStart + 1)..].Split('#')[0] : "";
        foreach (var queryItem in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            if (queryItem.Split('=')[0].Equals("key", StringComparison.OrdinalIgnoreCase)
                && !queryItem.Equals("key={apiKey}", StringComparison.Ordinal))
                throw new InvalidOperationException("Không đặt key trong URL template; dùng {apiKey} và mapsettings.local.json.");
    }

    public string GetTileUrlTemplate()
    {
        Validate();
        if (RequiresApiKey && string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Thiếu MapTiles:ApiKey trong mapsettings.local.json; chưa gửi request tile.");
        return UrlTemplate.Replace("{apiKey}", Uri.EscapeDataString(ApiKey), StringComparison.Ordinal);
    }

    // Leaflet sees a non-secret placeholder; WebView2 attaches credentials only
    // at the request boundary. No real key crosses WebMessageReceived/PostWebMessage.
    public string GetBrowserTileUrlTemplate()
    {
        Validate();
        if (RequiresApiKey && string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Thiếu MapTiles:ApiKey trong mapsettings.local.json; chưa gửi request tile.");
        return UrlTemplate.Replace("{apiKey}", "logistics-local-key", StringComparison.Ordinal);
    }

    public bool TryAuthorizeBrowserTileRequest(string uri, out string authorizedUri)
    {
        authorizedUri = "";
        if (!RequiresApiKey || string.IsNullOrWhiteSpace(ApiKey)) return false;
        var browser = GetBrowserTileUrlTemplate();
        var pattern = "^" + System.Text.RegularExpressions.Regex.Escape(browser)
            .Replace("\\{z}", "(?<z>[0-9]+)", StringComparison.Ordinal)
            .Replace("\\{x}", "(?<x>[0-9]+)", StringComparison.Ordinal)
            .Replace("\\{y}", "(?<y>[0-9]+)", StringComparison.Ordinal) + "$";
        var match = System.Text.RegularExpressions.Regex.Match(uri, pattern);
        if (!match.Success) return false;
        authorizedUri = GetTileUrlTemplate().Replace("{z}", match.Groups["z"].Value)
            .Replace("{x}", match.Groups["x"].Value).Replace("{y}", match.Groups["y"].Value);
        return true;
    }

    public static string SafeNetworkError(string? value) =>
        value is not null && System.Text.RegularExpressions.Regex.IsMatch(value, "^net::ERR_[A-Z0-9_]+$")
            ? value : "lỗi mạng";

    public bool IsTileRequest(string uri)
    {
        // Compare the whole template: unrelated requests must not enter tile diagnostics.
        if (RequiresApiKey && string.IsNullOrWhiteSpace(ApiKey)) return false;
        var template = UrlTemplate.Replace("{apiKey}", Uri.EscapeDataString(ApiKey), StringComparison.Ordinal);
        var pattern = "^" + System.Text.RegularExpressions.Regex.Escape(template)
            .Replace("\\{z}", "[0-9]+", StringComparison.Ordinal)
            .Replace("\\{x}", "[0-9]+", StringComparison.Ordinal)
            .Replace("\\{y}", "[0-9]+", StringComparison.Ordinal) + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(uri, pattern);
    }
}

public sealed record MapAttribution(string Text, string Url);
