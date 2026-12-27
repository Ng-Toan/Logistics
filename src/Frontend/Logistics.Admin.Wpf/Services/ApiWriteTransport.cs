using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace Logistics.Admin.Wpf.Services;

internal static class ApiWriteTransport
{
    public static async Task<T> SendJsonAsync<T>(
        HttpClient http,
        HttpRequestMessage request,
        JsonSerializerOptions? jsonOptions,
        string readFallback,
        string writeFallback,
        string uncertainMessage,
        bool parseValidationErrors = false,
        Func<HttpStatusCode, ApiProblemDetails, string>? mapErrorMessage = null,
        CancellationToken cancellationToken = default)
    {
        var isMutation = request.Method != HttpMethod.Get;
        if (isMutation)
        {
            request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (isMutation)
            {
                throw new AuthenticationApiException(uncertainMessage, isTimeout: true)
                {
                    OutcomeUnknown = true
                };
            }

            throw new AuthenticationApiException(readFallback, isTimeout: true)
            {
                OutcomeUnknown = false
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            if (isMutation)
            {
                throw new AuthenticationApiException(uncertainMessage)
                {
                    OutcomeUnknown = true
                };
            }

            throw new AuthenticationApiException(readFallback)
            {
                OutcomeUnknown = false
            };
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var (problem, validationErrors) = await ReadProblemAsync(
                    response,
                    jsonOptions,
                    parseValidationErrors,
                    cancellationToken);
                var statusCode = response.StatusCode;
                if ((int)statusCode >= 500)
                {
                    if (isMutation)
                    {
                        var mappedUncertain = statusCode == HttpStatusCode.ServiceUnavailable && mapErrorMessage is not null
                            ? mapErrorMessage(statusCode, problem)
                            : uncertainMessage;
                        throw new AuthenticationApiException(mappedUncertain, statusCode)
                        {
                            Code = problem.Code,
                            OutcomeUnknown = true,
                            ValidationErrors = validationErrors
                        };
                    }

                    var readMessage = mapErrorMessage?.Invoke(statusCode, problem) ?? readFallback;
                    throw new AuthenticationApiException(readMessage, statusCode)
                    {
                        Code = problem.Code,
                        OutcomeUnknown = false,
                        ValidationErrors = validationErrors
                    };
                }

                var fallback = isMutation ? writeFallback : readFallback;
                var message = mapErrorMessage?.Invoke(statusCode, problem)
                    ?? problem.FirstValidationError
                    ?? problem.Detail
                    ?? fallback;
                throw new AuthenticationApiException(message, statusCode)
                {
                    Code = problem.Code,
                    OutcomeUnknown = false,
                    ValidationErrors = validationErrors
                };
            }

            try
            {
                var value = jsonOptions is null
                    ? await response.Content.ReadFromJsonAsync<T>(cancellationToken)
                    : await response.Content.ReadFromJsonAsync<T>(jsonOptions, cancellationToken);
                if (value is null)
                {
                    throw new AuthenticationApiException(
                        isMutation ? uncertainMessage : readFallback,
                        response.StatusCode)
                    {
                        OutcomeUnknown = isMutation
                    };
                }

                return value;
            }
            catch (AuthenticationApiException)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AuthenticationApiException(
                    isMutation ? uncertainMessage : readFallback,
                    response.StatusCode,
                    isTimeout: ex is TaskCanceledException)
                {
                    OutcomeUnknown = isMutation
                };
            }
            catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException or HttpRequestException)
            {
                throw new AuthenticationApiException(
                    isMutation ? uncertainMessage : readFallback,
                    response.StatusCode)
                {
                    OutcomeUnknown = isMutation
                };
            }
        }
    }

    private static async Task<(ApiProblemDetails Problem, IReadOnlyDictionary<string, string[]>? ValidationErrors)>
        ReadProblemAsync(
            HttpResponseMessage response,
            JsonSerializerOptions? jsonOptions,
            bool parseValidationErrors,
            CancellationToken cancellationToken)
    {
        string body = string.Empty;
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
        {
            return (new ApiProblemDetails(null, null, null), null);
        }

        ApiProblemDetails problem = new(null, null, null);
        IReadOnlyDictionary<string, string[]>? errors = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    string? detail = root.TryGetProperty("detail", out var detailProp)
                        && detailProp.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(detailProp.GetString())
                        ? detailProp.GetString()
                        : null;
                    string? code = root.TryGetProperty("code", out var codeProp)
                        && codeProp.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(codeProp.GetString())
                        ? codeProp.GetString()
                        : null;
                    string? firstError = null;
                    if (root.TryGetProperty("errors", out var errorsProp) && errorsProp.ValueKind == JsonValueKind.Object)
                    {
                        var dict = new Dictionary<string, string[]>(StringComparer.Ordinal);
                        foreach (var property in errorsProp.EnumerateObject())
                        {
                            if (property.Value.ValueKind == JsonValueKind.Array)
                            {
                                var list = property.Value.EnumerateArray()
                                    .Where(item => item.ValueKind == JsonValueKind.String)
                                    .Select(item => item.GetString()!)
                                    .Where(text => !string.IsNullOrWhiteSpace(text))
                                    .ToArray();
                                if (list.Length > 0)
                                {
                                    dict[property.Name] = list;
                                    firstError ??= list[0];
                                }
                            }
                        }

                        if (parseValidationErrors && dict.Count > 0)
                        {
                            errors = dict;
                        }
                    }

                    problem = new ApiProblemDetails(detail, firstError, code);
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Keep empty problem details for non-JSON error payloads.
            }
        }

        return (problem, errors);
    }
}
