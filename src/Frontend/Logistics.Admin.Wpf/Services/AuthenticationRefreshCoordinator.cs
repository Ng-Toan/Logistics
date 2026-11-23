using System.Net;
using Microsoft.Extensions.Logging;

namespace Logistics.Admin.Wpf.Services;

public enum AuthenticationRefreshFailure { Connection, Timeout, Provider }
public sealed class AuthenticationRefreshException(AuthenticationRefreshFailure failure) : Exception("Không thể gia hạn phiên lúc này.")
{
    public AuthenticationRefreshFailure Failure { get; } = failure;
}

// One coordinator per session; the refresh client has no authenticated handler.
public sealed class AuthenticationRefreshCoordinator(IAuthenticationSession session, IAuthenticationApiClient refreshClient,
    ILogger<AuthenticationRefreshCoordinator>? logger = null)
{
    internal bool IsStaff => session.IsStaff;

    internal void RejectStaffToken(string? accessToken)
    {
        lock (_gate)
        {
            if (IsStaff && session.AccessToken == accessToken) session.Clear();
        }
    }
    private readonly object _gate = new();
    private Task<string?>? _flight;
    private string? _rejectedRefresh;
    private string? _rejectedAccess;

    public async Task<string?> GetTokenAsync(string? attemptedToken, bool force, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task<string?> flight;
        lock (_gate)
        {
            var access = session.AccessToken;
            if (string.IsNullOrWhiteSpace(access)) return null;
            var expired = session.AccessTokenExpiresAt is { } expires && expires <= DateTimeOffset.UtcNow;
            if (!expired && (!force || access != attemptedToken)) return access;
            var refresh = session.RefreshToken;
            if (string.IsNullOrWhiteSpace(refresh) || session.RefreshTokenExpiresAt is { } end && end <= DateTimeOffset.UtcNow)
            {
                if (IsStaff && !string.IsNullOrWhiteSpace(refresh)) session.Clear();
                return null;
            }
            if (_rejectedRefresh == refresh && _rejectedAccess == access) return null;
            if (_flight is { IsCompleted: false }) flight = _flight;
            else flight = _flight = RefreshAsync(access, refresh);
        }
        // One caller cancelling does not cancel refresh for other callers. Transport is bounded separately.
        return await flight.WaitAsync(token).ConfigureAwait(false);
    }

    private async Task<string?> RefreshAsync(string access, string refresh)
    {
        logger?.LogInformation("Authentication refresh started.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var response = await refreshClient.RefreshAsync(refresh, cancellationToken: deadline.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(response.AccessToken) || response.AccessTokenExpiresAt <= DateTimeOffset.UtcNow ||
                string.IsNullOrWhiteSpace(response.RefreshToken) || response.RefreshTokenExpiresAt is not { } end || end <= DateTimeOffset.UtcNow)
                throw new AuthenticationRefreshException(AuthenticationRefreshFailure.Provider);
            lock (_gate)
            {
                // A login/logout while refresh was in flight owns the new session.
                if (session.AccessToken == access && session.RefreshToken == refresh) session.Set(response);
                logger?.LogInformation("Authentication refresh succeeded.");
                return session.AccessToken;
            }
        }
        catch (AuthenticationApiException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            logger?.LogWarning("Authentication refresh rejected (HTTP {Status}).", (int)error.StatusCode.Value);
            lock (_gate)
            {
                if (session.AccessToken != access || session.RefreshToken != refresh) return session.AccessToken;
                _rejectedAccess = access; _rejectedRefresh = refresh;
                if (session.IsStaff) session.Clear();
                return null;
            }
        }
        catch (AuthenticationApiException error)
        {
            logger?.LogWarning("Authentication refresh failed; session retained (HTTP {Status}).", (int?)error.StatusCode);
            throw new AuthenticationRefreshException(error.IsTimeout ? AuthenticationRefreshFailure.Timeout :
                error.StatusCode is null ? AuthenticationRefreshFailure.Connection : AuthenticationRefreshFailure.Provider);
        }
        catch (OperationCanceledException)
        {
            logger?.LogWarning("Authentication refresh timed out; session retained.");
            throw new AuthenticationRefreshException(AuthenticationRefreshFailure.Timeout);
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or NotSupportedException)
        {
            logger?.LogWarning("Authentication refresh returned invalid data; session retained.");
            throw new AuthenticationRefreshException(AuthenticationRefreshFailure.Provider);
        }
        catch (AuthenticationRefreshException)
        {
            logger?.LogWarning("Authentication refresh returned invalid data; session retained.");
            throw;
        }
    }
}
