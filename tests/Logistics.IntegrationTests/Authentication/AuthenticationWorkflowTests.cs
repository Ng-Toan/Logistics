using Logistics.Application.Authentication;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Authentication;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.Authentication;

[Collection(Logistics.IntegrationTests.Support.PostgreSqlCollection.Name)]
public sealed class AuthenticationWorkflowTests
{
    private static readonly AuthenticationRequestContext Context = new("audit", "127.0.0.1", "test");
    private static Task<LoginResponse> Login(IAuthenticationService auth, string name, string password = WeekOneDatabase.Password,
        AccountRole role = AccountRole.Driver) => auth.LoginAsync(new LoginRequest { Username = name, Password = password }, role, Context);

    [PostgreSqlFact]
    public async Task WrongPasswordLocksTemporarily_ExactExpiryAllowsLoginAndResetsCounter()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        var account = await fixture.AccountAsync();
        await using var scope = fixture.Scope();
        var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
        for (var i = 0; i < 5; i++)
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Login(auth, account.Username, "wrong"));
        await Assert.ThrowsAsync<ForbiddenException>(() => Login(auth, account.Username));
        fixture.Clock.Advance(TimeSpan.FromMinutes(15));
        var session = await Login(auth, "  " + account.Username.ToUpperInvariant() + "  ");
        Assert.False(session.MustChangePassword);
        var stored = await scope.ServiceProvider.GetRequiredService<LogisticsDbContext>().Accounts.AsNoTracking().SingleAsync(a => a.Id == account.Id);
        Assert.Equal(0, stored.FailedLoginCount); Assert.Null(stored.LockoutEndAt);
    }

    [PostgreSqlFact]
    public async Task WrongRoleAndLockedAccountCannotCreateSession()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        var account = await fixture.AccountAsync(AccountRole.Driver);
        await using var scope = fixture.Scope();
        var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Login(auth, account.Username, role: AccountRole.Admin));
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var stored = await db.Accounts.SingleAsync(a => a.Id == account.Id);
        stored.Status = AccountStatus.Locked; await db.SaveChangesAsync();
        await Assert.ThrowsAsync<ForbiddenException>(() => Login(auth, account.Username, role: AccountRole.Driver));
        Assert.False(await db.RefreshTokens.AnyAsync(t => t.AccountId == account.Id));
    }

    [PostgreSqlFact]
    public async Task TemporaryPasswordOnlySession_ChangeIssuesRefreshAndRevokesPurpose()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        var account = await fixture.AccountAsync(temporary: true);
        await using var scope = fixture.Scope();
        var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
        var restricted = await Login(auth, account.Username);
        Assert.True(restricted.MustChangePassword); Assert.Null(restricted.RefreshToken);
        await Assert.ThrowsAsync<ForbiddenException>(() => auth.GetCurrentUserAsync(account.Id));
        var changed = await auth.ChangeTemporaryPasswordAsync(account.Id, new ChangePasswordRequest
        {
            CurrentPassword = WeekOneDatabase.Password, NewPassword = "Changed-test-password-456!", ConfirmNewPassword = "Changed-test-password-456!"
        }, Context);
        Assert.False(changed.MustChangePassword); Assert.False(string.IsNullOrWhiteSpace(changed.RefreshToken));
        Assert.False((await auth.GetCurrentUserAsync(account.Id)).MustChangePassword);
        var error = await Assert.ThrowsAsync<BadRequestException>(() => auth.ChangeTemporaryPasswordAsync(account.Id, new ChangePasswordRequest
        {
            CurrentPassword = "Changed-test-password-456!", NewPassword = "Second-test-password-789!",
            ConfirmNewPassword = "Second-test-password-789!"
        }, Context));
        Assert.Contains("không còn yêu cầu", error.Message);
    }

    [PostgreSqlFact]
    public async Task DriverTemporaryPasswordChangeRejectsWeakPassword()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        var account = await fixture.AccountAsync(temporary: true);
        await using var scope = fixture.Scope();
        var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();

        var error = await Assert.ThrowsAsync<BadRequestException>(() => auth.ChangeTemporaryPasswordAsync(
            account.Id, new ChangePasswordRequest
            {
                CurrentPassword = WeekOneDatabase.Password,
                NewPassword = "simple123",
                ConfirmNewPassword = "simple123"
            }, Context));

        Assert.Contains("chữ hoa", error.Message);
        Assert.True(account.MustChangePassword);
    }

    [PostgreSqlFact]
    public async Task TemporaryPasswordAndRefreshRejectAtExactExpiry()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        var temporary = await fixture.AccountAsync(temporary: true);
        var regular = await fixture.AccountAsync();
        await using var scope = fixture.Scope();
        var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
        var session = await Login(auth, regular.Username);
        fixture.Clock.Advance(TimeSpan.FromHours(24));
        await Assert.ThrowsAsync<ForbiddenException>(() => Login(auth, temporary.Username));
        fixture.Clock.Advance(TimeSpan.FromDays(6));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => auth.RefreshAsync(new RefreshTokenRequest { RefreshToken = session.RefreshToken! }, Context));
    }

    [PostgreSqlFact]
    public async Task ConcurrentRefreshOfSameToken_OneRotation_ReplayRevokesReplacement()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        var account = await fixture.AccountAsync();
        LoginResponse initial;
        await using (var scope = fixture.Scope()) initial = await Login(scope.ServiceProvider.GetRequiredService<IAuthenticationService>(), account.Username);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<(LoginResponse? Session, Exception? Error)> Refresh()
        {
            await using var scope = fixture.Scope(); await start.Task;
            try { return (await scope.ServiceProvider.GetRequiredService<IAuthenticationService>().RefreshAsync(new RefreshTokenRequest { RefreshToken = initial.RefreshToken! }, Context), null); }
            catch (UnauthorizedAccessException e) { return (null, e); }
        }
        var calls = new[] { Refresh(), Refresh() }; start.SetResult();
        var results = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Single(results, r => r.Session is not null);
        Assert.Single(results, r => r.Error is UnauthorizedAccessException);
        await using var read = fixture.Scope();
        var db = read.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var tokens = await db.RefreshTokens.Where(t => t.AccountId == account.Id).ToListAsync();
        Assert.Equal(2, tokens.Count); Assert.All(tokens, t => Assert.NotNull(t.RevokedAt));
        Assert.Single(tokens, t => t.ReplacedByTokenId != null);
    }

    [PostgreSqlFact]
    public async Task LogoutIsAccountScopedAndIdempotent_PasswordChangeRevokesAllSessions()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        var a = await fixture.AccountAsync(); var b = await fixture.AccountAsync();
        await using var scope = fixture.Scope();
        var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
        var one = await Login(auth, a.Username); var two = await Login(auth, a.Username); var other = await Login(auth, b.Username);
        await auth.LogoutAsync(a.Id, other.RefreshToken!);
        await auth.LogoutAsync(a.Id, one.RefreshToken!); await auth.LogoutAsync(a.Id, one.RefreshToken!);
        await auth.ChangePasswordAsync(a.Id, new ChangePasswordRequest
        { CurrentPassword = WeekOneDatabase.Password, NewPassword = "Changed-test-password-456!", ConfirmNewPassword = "Changed-test-password-456!" });
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var stored = await db.RefreshTokens.AsNoTracking().Where(t => t.AccountId == a.Id || t.AccountId == b.Id).ToListAsync();
        Assert.All(stored.Where(t => t.AccountId == a.Id), t => Assert.NotNull(t.RevokedAt));
        Assert.Null(Assert.Single(stored, t => t.AccountId == b.Id).RevokedAt);
    }
}
