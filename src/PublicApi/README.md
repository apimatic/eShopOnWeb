# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run in parallel to the one-time Basket → Order flow, with Maxio Advanced Billing as the
system of record. All endpoints need a JWT from `POST /api/authenticate`; the caller is the token's user.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans (products) of the configured Maxio product family |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe; idempotent while a live subscription to that plan exists |
| `GET /api/my-subscriptions` | The caller's subscriptions |
| `POST /api/subscriptions/{subscriptionId}/switch` `{ "planHandle": "..." }` | Immediate plan change; idempotent |
| `POST /api/subscriptions/{subscriptionId}/cancel` | Immediate cancellation; idempotent |

Configuration (section `Maxio:`; the host refuses to start without the required keys):

| Key | Source | |
| --- | --- | --- |
| `Maxio:ApiKey` | user-secrets, `Maxio__ApiKey` or `MAXIO_API_KEY` | required, secret |
| `Maxio:Subdomain` | user-secrets, `Maxio__Subdomain` or `MAXIO_SITE_SUBDOMAIN` | required unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | user-secrets, `Maxio__ProductFamilyHandle` or `MAXIO_DEFAULT_PRODUCT_FAMILY` | required |
| `Maxio:BaseUrl` | user-secrets / `Maxio__BaseUrl` | optional; used verbatim instead of the subdomain-derived address |
| `Maxio:Environment` | `Maxio__Environment` or `MAXIO_ENVIRONMENT` | optional, `US` (default) or `EU` |

Never put the values in `appsettings*.json`. For local development:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

The Maxio .NET SDK is not on NuGet; `src/Infrastructure` references it from the maxio Claude Code plugin. Its
location defaults to the plugin directory next to this clone; override it with `-p:MaxioSdkProject=<path to
MaxioAdvancedBilling.csproj>` (or a `MaxioSdkProject` environment variable). The SDK needs the .NET 10 SDK to
build (`global.json` rolls forward); the apps still target and run on .NET 8.
