# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

The `/api/plans`, `/api/subscriptions/...` and `/api/admin/...` billing endpoints call Maxio through the
Maxio Advanced Billing .NET SDK. The API refuses to start unless these settings exist (user-secrets,
environment variables such as `Maxio__ApiKey`, or any other configuration source):

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | Maxio API key |
| `Maxio:Subdomain` | the Maxio site subdomain (use a test site) |
| `Maxio:Environment` | `US` or `EU` |
| `Maxio:BaseUrl` | optional; when set it is used verbatim as the API base address |

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
```

The SDK is referenced from the Maxio plugin's checkout (`ProjectReference` in `PublicApi.csproj`, a path
that only exists where the plugin is installed next to this repository); re-point it on another machine.
