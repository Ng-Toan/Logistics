using System.Net;

namespace Logistics.Admin.Wpf.Services;

public sealed class AuthenticationApiException(string message, HttpStatusCode? statusCode = null, bool isTimeout = false) : Exception(message)
{
    public string? Code { get; init; }
    public bool OutcomeUnknown { get; init; }
    public IReadOnlyList<Logistics.Contracts.TransportRequests.TransportRequestReviewWarning> Warnings { get; init; } = [];
    public IReadOnlyDictionary<string, string[]>? ValidationErrors { get; init; }
    public HttpStatusCode? StatusCode { get; } = statusCode;
    public bool IsTimeout { get; } = isTimeout;
}
