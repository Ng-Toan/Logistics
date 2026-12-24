using Logistics.Application.Contracts;
using PdfSharp.Fonts;

namespace Logistics.Infrastructure.Common;

// Production deployments provide licensed TTF files via LOGISTICS_CONTRACT_FONT_REGULAR
// and LOGISTICS_CONTRACT_FONT_BOLD. On Windows, installed Segoe UI is used without redistribution.
public static class LogisticsPdfFontResolver
{
    public const string FontFamilyName = "LogisticsSans";

    private static readonly object LockObject = new();
    private static readonly IFontResolver Instance = new SharedFontResolver();

    public static void EnsureRegistered()
    {
        lock (LockObject)
        {
            if (GlobalFontSettings.FontResolver is null)
            {
                GlobalFontSettings.FontResolver = Instance;
            }
        }
    }

    public static string? ResolveFontPath(bool bold)
    {
        var envName = bold ? "LOGISTICS_CONTRACT_FONT_BOLD" : "LOGISTICS_CONTRACT_FONT_REGULAR";
        var path = Environment.GetEnvironmentVariable(envName);
        if (string.IsNullOrWhiteSpace(path) && OperatingSystem.IsWindows())
        {
            path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Fonts),
                bold ? "segoeuib.ttf" : "segoeui.ttf");
        }

        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    private sealed class SharedFontResolver : IFontResolver
    {
        public FontResolverInfo ResolveTypeface(string familyName, bool bold, bool italic) =>
            new(bold ? "bold" : "regular");

        public byte[] GetFont(string faceName)
        {
            var isBold = string.Equals(faceName, "bold", StringComparison.Ordinal);
            var path = ResolveFontPath(isBold);
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                throw new ContractUnavailableException("Thiếu font TTF hỗ trợ tiếng Việt cho PDF.");
            }

            return File.ReadAllBytes(path);
        }
    }
}
