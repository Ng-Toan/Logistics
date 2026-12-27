using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace Logistics.Admin.Wpf.Services;

public sealed class AuthenticatedHttpHandler(AuthenticationRefreshCoordinator refresh) : DelegatingHandler
{
    internal static readonly HttpRequestOptionsKey<Func<HttpContent>> RefreshContent = new("Logistics.Auth.ContentFactory");
    internal static readonly HttpRequestOptionsKey<bool> NoReplay = new("Logistics.Auth.NoReplay");
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Login and refresh are anonymous. Never recurse through refresh for these calls.
        if (request.Headers.Authorization?.Scheme != "Bearer") return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var attempted = request.Headers.Authorization.Parameter;
        var access = await refresh.GetTokenAsync(attempted, false, cancellationToken).ConfigureAwait(false);
        if (access is null) return new(HttpStatusCode.Unauthorized) { RequestMessage = request };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        if (request.Options.TryGetValue(RefreshContent, out var contentFactory))
        {
            request.Content?.Dispose();
            request.Content = contentFactory();
        }
        var noReplay = request.Options.TryGetValue(NoReplay, out var noReplayFlag) && noReplayFlag;
        if (noReplay)
        {
            var singleResponse = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (refresh.IsStaff && singleResponse.StatusCode == HttpStatusCode.Unauthorized)
            {
                try
                {
                    await refresh.GetTokenAsync(access, true, cancellationToken).ConfigureAwait(false);
                }
                catch (AuthenticationRefreshException)
                {
                }
                catch
                {
                    singleResponse.Dispose();
                    throw;
                }
            }
            return singleResponse;
        }
        // Clone before first send: request/content cannot be resent as the same message.
        using var retry = new HttpRequestMessage(request.Method, request.RequestUri) { Version = request.Version, VersionPolicy = request.VersionPolicy };
        foreach (var header in request.Headers) retry.Headers.TryAddWithoutValidation(header.Key, header.Value);
        if (request.Content is not null)
        {
            retry.Content = new ByteArrayContent(await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
            foreach (var header in request.Content.Headers) retry.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized) return response;
        if (access != attempted)
        {
            refresh.RejectStaffToken(access);
            return response;
        }
        try
        {
            var updated = await refresh.GetTokenAsync(access, true, cancellationToken).ConfigureAwait(false);
            if (updated is null) return response;
            retry.Headers.Authorization = new AuthenticationHeaderValue("Bearer", updated);
            if (contentFactory is not null) { retry.Content?.Dispose(); retry.Content = contentFactory(); }
            response.Dispose();
            // Deliberately bypass this handler: a second 401 is returned, never refreshed again.
            var retried = await base.SendAsync(retry, cancellationToken).ConfigureAwait(false);
            if (retried.StatusCode == HttpStatusCode.Unauthorized) refresh.RejectStaffToken(updated);
            return retried;
        }
        catch { response.Dispose(); throw; }
    }
}
