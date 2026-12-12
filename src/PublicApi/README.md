# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions sit beside the one-time Catalog → Basket → Order flow. Maxio is the system of
record: nothing about a subscription is stored locally.

| Endpoint | Auth | Purpose |
| --- | --- | --- |
| `GET /api/subscription-plans` | JWT | Plans in the configured product family (archived ones excluded) |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | JWT | Subscribe the caller. `201` when created, `200` when it already existed (repeats are safe) |
| `GET /api/my-subscriptions` | JWT | The caller's subscriptions: plan, price, state, next billing date |

The caller is identified by the token's user name; it maps to a Maxio customer through a deterministic,
non-reversible customer reference, and each (user, plan) maps to a deterministic subscription reference.
Double submits, retries, dropped connections and restarts therefore all resolve to the same Maxio records.
Subscriptions use invoice-based collection (`remittance` or `invoice`, chosen from the site's invoicing
architecture), so no card is captured.

### Configuration

Bound from the `Maxio:` section and validated at startup (the host refuses to start when a value is missing):

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Secret. Never put it in `appsettings*.json` |
| `Maxio:Subdomain` | unless `Maxio:BaseUrl` is set | The Maxio site; the API host is derived from it |
| `Maxio:ProductFamilyHandle` | yes | The product family whose plans are offered |
| `Maxio:BaseUrl` | no | When set, used verbatim as the API base address |

For local development, use user-secrets:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

Elsewhere, use environment variables (`Maxio__ApiKey`, …) or a secret store.

The Maxio .NET SDK is referenced as a project from the `maxio` Claude Code plugin's install directory
(see `PublicApi.csproj`). A machine or CI runner without that plugin at the same relative path cannot build
`PublicApi` (or its Docker image) until the reference is pointed at its copy of the SDK.
