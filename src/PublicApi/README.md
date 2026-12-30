# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run in parallel to the one-time Catalog → Basket → Order flow, with Maxio Advanced
Billing as the system of record. Code: `Billing/` (service, settings, error mapping) and `SubscriptionEndpoints/`.

All endpoints require a JWT from `POST /api/authenticate`; the caller is identified from the token.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans on offer: the products of the configured Maxio product family |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe (idempotent: an existing live subscription to the plan is returned, `200`; a new one is `201`) |
| `GET /api/my-subscriptions` | The caller's subscriptions: plan, price, state, next billing date |
| `POST /api/subscriptions/{id}/switch` `{ "planHandle": "..." }` | Move a subscription to another plan immediately (prorated) |
| `POST /api/subscriptions/{id}/cancel` | Cancel a subscription immediately |

Errors return `{ statusCode, message, errors }`: `400` unknown plan, `404` not yours / not found, `409` wrong state,
`422` declined by Maxio (its reasons in `errors`), `503` Maxio unavailable, `504` outcome unknown, `502` integration
misconfigured.

### Configuration

Settings bind from the `Maxio` section; the host refuses to start when a required one is missing. Never put
values in `appsettings*.json` — use user-secrets locally and environment variables / a secret store elsewhere:

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Maxio API key |
| `Maxio:Subdomain` | unless `Maxio:BaseUrl` is set | Maxio site subdomain (base URL `https://{subdomain}.chargify.com`) |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are the plans |
| `Maxio:BaseUrl` | no | Overrides the API base address verbatim |

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

The Maxio .NET SDK is not on NuGet; it is built from the source shipped with the `maxio` Claude Code plugin.
`PublicApi.csproj` references it through the `MaxioSdkProject` MSBuild property — override it
(`dotnet build -p:MaxioSdkProject=<path>/MaxioAdvancedBilling.csproj`) when the plugin is installed elsewhere.
The SDK needs the .NET 10 SDK to build (`global.json` rolls forward); PublicApi still targets `net8.0`.

Subscriptions are created with non-automatic collection (`remittance`, or `invoice` on statement-based sites),
so no card is captured: Maxio invoices the shopper instead.
