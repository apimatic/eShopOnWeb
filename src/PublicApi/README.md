# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. Maxio is the system of record: no customer or subscription data is stored locally.

| Route | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Live plans: the products of the configured Maxio product family (`isComplete` is false if the list was cut short). |
| `POST /api/subscriptions` | `{ "planHandle": "...", "firstName"?: "...", "lastName"?: "..." }`. Finds or creates the caller's Maxio customer, then subscribes it. Idempotent per (user, plan): `201` when this call created the subscription, `200` with the same subscription on any repeat. |
| `GET /api/my-subscriptions` | The caller's subscriptions as Maxio holds them (plan, price, state, next billing date). |

All three require a JWT from `POST /api/authenticate`; the caller's identity comes from the token.

Configuration (section `Maxio:`; the host refuses to start when a required value is missing):

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Secret. Keep it in user-secrets / a secret store, never in `appsettings*.json`. |
| `Maxio:Subdomain` | unless `Maxio:BaseUrl` is set | The Maxio site subdomain. |
| `Maxio:ProductFamilyHandle` | yes | The product family whose products are offered as plans. |
| `Maxio:BaseUrl` | no | When set, used verbatim as the API base address instead of the subdomain-derived one. |
| `Maxio:Environment` | no | Hosting region, `US` (default) or `EU`. |

Local setup from the `MAXIO_*` environment variables (run in `src/PublicApi`):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
dotnet user-secrets set "Maxio:Environment" "$MAXIO_ENVIRONMENT"
```

Subscriptions are created without a payment method, so they are invoiced rather than charged automatically: `remittance` on Relationship Invoicing sites, `invoice` on statement-based sites (read from the site's settings).

The Maxio .NET SDK is not on NuGet: it is referenced as a project from the `maxio` Claude Code plugin (see `MaxioSdkProjectPath` in `PublicApi.csproj`, overridable with `-p:MaxioSdkProjectPath=...`), and it needs a .NET 10 SDK to build.

