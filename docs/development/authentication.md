# Authentication development setup

The API reads `Jwt:SigningKey` and the optional development Admin seed credentials from configuration. Keep all secret values out of tracked settings files.

Configure them for the API project with .NET User Secrets, substituting your own values:

```powershell
dotnet user-secrets set "Jwt:SigningKey" "<a-random-signing-key-at-least-32-characters>" --project src/Backend/Logistics.Api
dotnet user-secrets set "DevelopmentAdmin:Username" "<development-admin-username>" --project src/Backend/Logistics.Api
dotnet user-secrets set "DevelopmentAdmin:TemporaryPassword" "<development-temporary-password>" --project src/Backend/Logistics.Api
```

The seed runs only in the Development environment, only when both Admin seed settings are present, and only when no Admin account exists. The created account must change its temporary password at first login. Remove the two `DevelopmentAdmin` secrets after the account has been created.

## WPF session refresh (LOG-18)

`AuthenticatedHttpHandler` and the singleton `AuthenticationRefreshCoordinator` share `IAuthenticationSession` across the authentication, Geo and route suggestion clients. Expired access tokens and authenticated requests returning 401 can trigger one shared refresh; concurrent callers join it. The handler updates the bearer token and replays at most once. A second 401 is returned, and 403/provider failures do not trigger refresh. Refresh network/timeout failures are distinct from refresh rejection. Login/refresh use an independent transport, avoiding recursion; logout uses the current rotated refresh token.

This affects authenticated account operations as well as Map Test. Review `AuthenticationRefreshTests` for rejected refresh, concurrency, stale sessions, network failure and replay still returning 401. Map points and routes are retained when reauthentication is needed. See [Map Test handoff](geospatial.md) for the scope and local verification steps.
