# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions are an additive capability alongside the existing one-time catalog/basket/order flow. All subscription endpoints require a JWT bearer token from `POST /api/authenticate`.

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Plans in the configured product family that can be subscribed without card capture. |
| `POST` | `/api/subscriptions` | Subscribe the caller to a plan. Body: `{ "planHandle": "<handle>" }`. |
| `GET` | `/api/my-subscriptions` | The caller's subscriptions from Maxio, with state, price and next billing date. |

`POST /api/subscriptions` returns `201 Created` with `createdNew: true` for a new subscription. Repeating the same request (including simultaneous double-clicks) returns `200 OK` with `createdNew: false` and the same subscription: Maxio enforces uniqueness of the deterministic subscription reference derived from the caller's login and the plan handle, and the service reads the existing record back when the unique constraint fires.

### Configuration

The Maxio integration binds the `Maxio` configuration section with exactly these keys:

- `Maxio:ApiKey` — from `MAXIO_API_KEY`
- `Maxio:Subdomain` — from `MAXIO_SITE_SUBDOMAIN`
- `Maxio:ProductFamilyHandle` — from `MAXIO_DEFAULT_PRODUCT_FAMILY`
- `Maxio:BaseUrl` — optional; when set, used verbatim instead of deriving the host from the subdomain

For local development, load these into user-secrets (never into files in this repository):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

`MAXIO_ENVIRONMENT` selects the regional host when `Maxio:BaseUrl` is absent (`US` → `https://{subdomain}.chargify.com`, `EU` → `https://{subdomain}.ebilling.maxio.com`). Maxio Basic authentication uses the API key as username and `x` as password.

Run locally without SQL Server by setting `UseOnlyInMemoryDatabase=true`. Subscription state is not stored in the app database: Maxio remains the system of record, so subscriptions still appear after an in-memory database restart.
