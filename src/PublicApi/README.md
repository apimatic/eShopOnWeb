# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

JWT-authenticated endpoints, with Maxio as the system of record (nothing is stored locally):

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans = non-archived products of the configured Maxio product family |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe (idempotent: an existing live subscription to that plan is returned with 200, a new one with 201) |
| `GET /api/my-subscriptions` | The caller's subscriptions in every state |
| `POST /api/subscriptions/{id}/switch` `{ "planHandle": "..." }` | Immediate plan change |
| `POST /api/subscriptions/{id}/cancel` | Immediate cancellation |

Configuration (section `Maxio:`; the host refuses to start when it is incomplete). Never put values in a file in this repo:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
# optional: dotnet user-secrets set "Maxio:BaseUrl" "https://<host>"   (used verbatim instead of https://<subdomain>.chargify.com)
```

Outside Development use environment variables (`Maxio__ApiKey`, ...) or a secret store.

The Maxio .NET SDK is not on NuGet; it ships as source in the `maxio` Claude Code plugin. `PublicApi.csproj` references it at
`../../../marketplace/plugins/maxio/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` by default; override with
`dotnet build -p:MaxioSdkProject=<path>`. Building needs the .NET 10 SDK (`global.json` rolls forward to the latest major).
