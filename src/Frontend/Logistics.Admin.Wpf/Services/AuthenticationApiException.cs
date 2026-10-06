using System.Net;

namespace Logistics.Admin.Wpf.Services;

public sealed class AuthenticationApiException(string message, HttpStatusCode? statusCode = null, bool isTimeout = false) : Exception(message)
{
    public HttpStatusCode? StatusCode { get; } = statusCode;
    public bool IsTimeout { get; } = isTimeout;
}
