using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Logistics.Admin.Wpf.Services;

internal static class UserFacingError
{
    public const string DefaultUncertainMessage =
        "Chưa xác định được kết quả từ máy chủ. Hãy tải lại để đối chiếu trước khi thao tác tiếp.";

    public static string Format(Exception ex, string fallback, string? uncertainFallback = null)
    {
        var uncertain = uncertainFallback ?? DefaultUncertainMessage;
        if (ex is AuthenticationApiException apiEx)
        {
            if (apiEx.OutcomeUnknown)
            {
                return uncertain;
            }

            if ((int?)apiEx.StatusCode >= 500)
            {
                return uncertainFallback ?? fallback;
            }

            if (apiEx.StatusCode is HttpStatusCode.BadRequest
                or HttpStatusCode.Conflict
                or HttpStatusCode.UnprocessableEntity
                or HttpStatusCode.Forbidden
                or HttpStatusCode.NotFound
                or HttpStatusCode.Unauthorized
                or null)
            {
                if (!string.IsNullOrWhiteSpace(apiEx.Message) && !LooksRaw(apiEx.Message))
                {
                    return apiEx.Message;
                }

                return fallback;
            }

            return fallback;
        }

        if (ex is HttpRequestException
            or TaskCanceledException
            or OperationCanceledException
            or IOException
            or JsonException)
        {
            return uncertain;
        }

        return fallback;
    }

    public static bool LooksRaw(string text)
    {
        if (text.Length > 500)
        {
            return true;
        }

        string[] markers =
        [
            "<html",
            "<!doctype",
            "System.",
            "Npgsql",
            "Exception:",
            "StackTrace",
            "\n   at ",
            "SELECT ",
            "INSERT ",
            "UPDATE ",
            "DELETE "
        ];

        foreach (var marker in markers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
