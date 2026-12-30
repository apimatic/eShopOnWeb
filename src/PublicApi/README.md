# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. Maxio is the system of record; nothing is stored locally.

| Endpoint (JWT required) | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans offered (non-archived products of the configured product family) |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe. Idempotent per user and plan: 201 when created, 200 with the existing live subscription otherwise |
| `GET /api/my-subscriptions` | The caller's subscriptions, newest first |
| `POST /api/subscriptions/{subscriptionId}/switch` `{ "planHandle": "..." }` | Move a subscription to another plan (immediate product change) |
| `POST /api/subscriptions/{subscriptionId}/cancel` | Cancel immediately (idempotent) |

Configuration (section `Maxio`; the host refuses to start if a required key is missing):

| Key | Notes |
| --- | --- |
| `Maxio:ApiKey` | Required. Falls back to the `MAXIO_API_KEY` environment variable when blank |
| `Maxio:Subdomain` | Required unless `Maxio:BaseUrl` is set. Fallback `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | Required. Fallback `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional; used verbatim as the API base address instead of the subdomain |
| `Maxio:Environment` | Optional `US` (default) or `EU`. Fallback `MAXIO_ENVIRONMENT` |
| `Maxio:CustomerReferencePrefix`, `Maxio:AttemptTimeoutSeconds`, `Maxio:CallBudgetSeconds`, `Maxio:PlanCatalogCacheSeconds` | Optional tuning (defaults `eshop-`, 10, 30, 60) |

Keep secrets out of the repo. In development, load them into user-secrets:

```powershell
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY
```

Subscriptions are created with invoice-based collection (`remittance`, or `invoice` on legacy statement sites), so no card is captured at signup. The SDK is referenced as a project from the locally installed `maxio` Claude Code plugin (`PublicApi.csproj`). Re-point that `ProjectReference` if the plugin lives elsewhere. Design notes and the verified Maxio contract are in `/maxio-advanced-billing-plan.md`.
