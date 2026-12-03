# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

The billing endpoints (`/api/plans`, `/api/subscriptions/...`, `/api/admin/plans/...`, `/api/admin/subscriptions/...`) call Maxio
through its C# SDK. Settings live in the `Maxio:` section and the host refuses to start when a required one is missing:

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | Maxio API key (user-secrets / secret store only) |
| `Maxio:Subdomain` | Maxio site subdomain |
| `Maxio:Environment` | `US` or `EU` |
| `Maxio:BaseUrl` | optional; when set it is used verbatim as the API base address |

Set them with `dotnet user-secrets set "Maxio:ApiKey" "<value>"` from `src/PublicApi`; never commit values.
The SDK is referenced from the Maxio plugin's `sdk/dotnet` folder, so the project builds only where that plugin is installed at that path.
