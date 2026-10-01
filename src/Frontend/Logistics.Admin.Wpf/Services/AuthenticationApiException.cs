using System.Net;

namespace Logistics.Admin.Wpf.Services;

public sealed class AuthenticationApiException(string message, HttpStatusCode? statusCode = null) : Exception(message)
{
    public HttpStatusCode? StatusCode { get; } = statusCode;
}
