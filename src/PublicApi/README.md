# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Billing endpoints (`/api/plans`, `/api/subscriptions...`, `/api/admin/plans...`, `/api/admin/subscriptions/...`) call Maxio
through the Maxio Advanced Billing .NET SDK. Settings come from the `Maxio:` configuration section and are never stored in the repo:

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key (required) |
| `Maxio:Subdomain` | site subdomain (required unless `Maxio:BaseUrl` is set) |
| `Maxio:Environment` | `US` or `EU` (required) |
| `Maxio:BaseUrl` | optional; used verbatim as the API base address instead of one derived from the subdomain |

Load them with `dotnet user-secrets set "Maxio:ApiKey" "<value>"` (same for the others). The host refuses to start when a required setting is missing.
The project references the SDK source that ships in the Maxio plugin, so it builds only where that plugin is installed at the referenced path.
