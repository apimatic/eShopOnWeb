# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

# Maxio Subscription Billing

This API also exposes **recurring-subscription billing** powered by [Maxio Advanced
Billing](https://developers.chargify.com/) (formerly Chargify). This is an additive,
parallel capability — the existing one-time commerce flow (Catalog → Basket → Order) is
unchanged. Maxio is the billing system of record: customers, plans (products), price
points, and subscriptions all live in Maxio.

The Maxio OpenAPI specification vendored in the repository root (`maxio-spec/`) is the
authoritative contract for every Maxio interaction; the client in
`src/Infrastructure/Maxio` is hand-written against it.

## Endpoints

| Method | Route | Auth | Description |
|--------|-------|------|-------------|
| GET | `/api/subscription-plans` | anonymous | Lists the subscribable plans (the products of the configured Maxio product family) with their price points. |
| POST | `/api/subscriptions` | JWT (bearer) | Subscribes the authenticated shopper to a plan. Idempotent: a re-submit returns the shopper's existing subscription instead of creating a duplicate. |
| GET | `/api/my-subscriptions` | JWT (bearer) | Lists the authenticated shopper's subscriptions (plan, price, state, next billing date). |

The caller's identity for the authenticated endpoints comes from the JWT issued by
`POST /api/authenticate`. The shopper's **user name** is used as the Maxio customer
`reference` — it is unique per user and stable across restarts, and Maxio enforces
uniqueness of the reference, which is what makes customer creation idempotent.

### Example: subscribe flow

```bash
# 1. Get a bearer token (default seeded demo user)
TOKEN=$(curl -sk -X POST https://localhost:53823/api/authenticate \
  -H "Content-Type: application/json" \
  -d '{"username":"demouser@microsoft.com","password":"<DEFAULT_PASSWORD>"}' \
  | python -c "import sys,json;print(json.load(sys.stdin)['token'])")

# 2. Browse plans
curl -sk https://localhost:53823/api/subscription-plans -H "Authorization: Bearer $TOKEN"

# 3. Subscribe to a plan (by product handle; productId also accepted)
curl -sk -X POST https://localhost:53823/api/subscriptions \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"productHandle":"eshop-pro"}'
# → 201 with the new subscription; 200 with the existing one if already subscribed

# 4. See it in your account
curl -sk https://localhost:53823/api/my-subscriptions -H "Authorization: Bearer $TOKEN"
```

## Configuration

All settings are bound from the `Maxio:` configuration section. **No secret values belong
in the repository** — provide them via .NET user-secrets (Development) or environment
variables:

| Key | Env var fallback | Description |
|-----|------------------|-------------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio API key (sent as the Basic-auth username; password is `x`, per the spec). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Maxio site subdomain (the `{site}` in the API server template). |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Handle of the product family whose products are the subscription plans. |
| `Maxio:BaseUrl` | — | Optional override: used verbatim as the API base address instead of deriving one from the subdomain. |
| `Maxio:Environment` | `MAXIO_ENVIRONMENT` | `US` (default) → `https://{site}.chargify.com`; `EU` → `https://{site}.ebilling.maxio.com` (per the spec's server configuration). |
| `Maxio:PaymentCollectionMethod` | — | Payment collection method for created subscriptions (`automatic` / `remittance` / `prepaid`, per the spec). Defaults to `remittance` because the subscribe flow collects no payment method; sites that auto-charge cards collected elsewhere can set `automatic`. |

Load the credentials into user-secrets (values come from the environment; they are stored
outside the repository, under `%APPDATA%\Microsoft\UserSecrets`):

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

When Maxio is not configured at all, the app still starts; Maxio-backed endpoints fail
with `503` and an explanatory message (see `ExceptionMiddleware`).

## Running locally

```bash
# in-memory database (no SQL Server LocalDB required)
UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi --launch-profile PublicApi
# Swagger UI: https://localhost:53823/swagger
```

Note: the in-memory identity database is re-seeded on every start, so users (and hence
the shopper ↔ Maxio-customer mapping via user name) behave consistently across restarts,
but any locally persisted state does not survive one.