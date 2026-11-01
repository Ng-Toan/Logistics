using Logistics.Application.Quotations;
using Logistics.Infrastructure.Quotations;
using Microsoft.Extensions.Options;

namespace Logistics.Api.Quotations;

// Local preparation only. Production never creates directories or tolerates
// startup validation through this helper. No database, transport or job access.
internal static class QuotationLocalConfiguration
{
    public static bool Check(WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<QuotationDeliveryOptions>>().Value;
        if (!options.Enabled)
        {
            app.Logger.LogInformation("Quotation email is disabled; no quotation worker delivery will run.");
            return true;
        }
        try
        {
            if (app.Environment.IsDevelopment() && options.IsValid && Path.IsPathFullyQualified(options.KeyRingPath))
                Directory.CreateDirectory(options.KeyRingPath); // Keep all existing keys.
            app.Services.GetRequiredService<IQuotationPayloadProtector>().EnsureReady();
            app.Logger.LogInformation("Quotation email configuration is ready; no SMTP message was sent by this check.");
            return true;
        }
        catch (Exception error) when (error is QuotationDeliveryUnavailableException or OptionsValidationException
            or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            // Do not log raw filesystem/provider errors, paths, tokens or credentials.
            app.Logger.LogWarning("Quotation email configuration is unavailable ({ErrorType}); publication/resend are blocked and the worker will not claim jobs. Other Development modules may continue.", error.GetType().Name);
            return false;
        }
    }
}
