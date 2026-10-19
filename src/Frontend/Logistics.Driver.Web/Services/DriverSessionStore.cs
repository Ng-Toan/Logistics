using System.Security.Cryptography;
using Logistics.Contracts.Authentication;
using Microsoft.Extensions.Caching.Memory;

namespace Logistics.Driver.Web.Services;

public sealed class DriverSessionStore(IMemoryCache cache)
{
    public string Add(LoginResponse response)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var session = new DriverSession(response);
        cache.Set(id, session, session.ExpiresAt);
        return id;
    }

    public bool TryGet(string? id, out DriverSession? session)
    {
        session = null;
        if (id is null || !cache.TryGetValue(id, out DriverSession? found) || found is null) return false;
        if (found.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            cache.Remove(id);
            return false;
        }
        session = found;
        return true;
    }

    public void Remove(string? id)
    {
        if (id is not null) cache.Remove(id);
    }

    public void Renew(string id, DriverSession session) => cache.Set(id, session, session.ExpiresAt);
}

public sealed class DriverSession(LoginResponse response)
{
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public string AccessToken { get; private set; } = response.AccessToken;
    public string? RefreshToken { get; private set; } = response.RefreshToken;
    public DateTimeOffset AccessExpiresAt { get; private set; } = response.AccessTokenExpiresAt;
    public DateTimeOffset ExpiresAt { get; private set; } = response.MustChangePassword
        ? response.AccessTokenExpiresAt : response.RefreshTokenExpiresAt ?? response.AccessTokenExpiresAt;
    public bool MustChangePassword { get; } = response.MustChangePassword;

    public void Update(LoginResponse response)
    {
        AccessToken = response.AccessToken;
        RefreshToken = response.RefreshToken;
        AccessExpiresAt = response.AccessTokenExpiresAt;
        ExpiresAt = response.RefreshTokenExpiresAt ?? response.AccessTokenExpiresAt;
    }
}
