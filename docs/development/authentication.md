# Authentication development setup

The API reads `Jwt:SigningKey` and the optional development Admin seed credentials from configuration. Keep all secret values out of tracked settings files.

Configure them for the API project with .NET User Secrets, substituting your own values:

```powershell
dotnet user-secrets set "Jwt:SigningKey" "<a-random-signing-key-at-least-32-characters>" --project src/Backend/Logistics.Api
dotnet user-secrets set "DevelopmentAdmin:Username" "<development-admin-username>" --project src/Backend/Logistics.Api
dotnet user-secrets set "DevelopmentAdmin:TemporaryPassword" "<development-temporary-password>" --project src/Backend/Logistics.Api
```

The seed runs only in the Development environment, only when both Admin seed settings are present, and only when no Admin account exists. The created account must change its temporary password at first login. Remove the two `DevelopmentAdmin` secrets after the account has been created.
