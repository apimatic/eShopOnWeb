# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

The `/api/plans`, `/api/subscriptions/**` and `/api/admin/**` billing endpoints use Maxio Advanced Billing through the Maxio C# SDK.
Settings come from the `Maxio:` configuration section: `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment` (`Us`/`Eu`) and the optional `Maxio:BaseUrl` override (used verbatim). The app refuses to start when the key or subdomain is missing. Keep the values out of the repository, e.g.:

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<site subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:Environment" "Us" --project src/PublicApi
```

The project references the SDK source that ships with the Maxio plugin by a path on this machine; re-point the `ProjectReference` in `PublicApi.csproj` where the plugin is installed elsewhere.
