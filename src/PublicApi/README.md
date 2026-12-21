# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

# Subscription Billing (Maxio Advanced Billing)

The `SubscriptionEndpoints` folder adds recurring-subscription billing on top of
eShopOnWeb, with [Maxio Advanced Billing](https://developers.maxio.com/) as the billing
system of record. It is an additive, parallel capability: the existing one-time
catalog/basket/order commerce flow is untouched.

## Endpoints

All three endpoints are JWT-authenticated (the caller's identity comes from the token
issued by `POST /api/authenticate`).

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/subscription-plans` | Lists the subscribable plans (products) in the configured Maxio product family. |
| POST | `/api/subscriptions` | Subscribes the authenticated user to a plan (`{"planHandle": "..."}`). Ensures a Maxio customer exists for the user, enrolls them, and returns plan/price/state/next-billing-date. |
| GET | `/api/my-subscriptions` | Lists the authenticated user's subscriptions, read live from Maxio. |

### Idempotency

Subscribe is safe to repeat (e.g. a double-clicked button):

- Customers are keyed by a deterministic Maxio `reference` (`eshop-{userId}`); Maxio
  enforces reference uniqueness, so two customers are never created for one user.
- Subscriptions are keyed by a deterministic reference per user/plan
  (`eshopsub-{userId}-{planHandle}-g{n}`) and created with a `uniqueness_token`.
  Re-subscribing returns the existing active subscription (HTTP 200, `created: false`)
  instead of creating a duplicate; after a cancellation, the next generation is used.

A local `UserSubscriptions` table (in `CatalogContext`) records the userId ↔
Maxio subscription mapping; Maxio remains the source of truth.

## Configuration

Settings are bound from the `Maxio:` configuration section (no values are stored in the
repository):

| Key | Environment variable | Purpose |
|-----|----------------------|---------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio API key (secret). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Maxio site subdomain. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family that contains the plans. |
| `Maxio:BaseUrl` | — | Optional override; used verbatim instead of deriving the API base address from the subdomain. |
| `Maxio:Environment` | `MAXIO_ENVIRONMENT` | Optional; `US` (default) or `EU`. |
| `Maxio:PaymentCollectionMethod` | — | Optional; defaults to `remittance` so subscriptions can be created without capturing a card. |

When `BaseUrl` is not set, the API base address is derived as
`https://{Subdomain}.chargify.com` (US) or `https://{Subdomain}.ebilling.maxio.com` (EU).

### Loading the credentials (user-secrets)

The credentials live in the environment; load them into .NET user-secrets (stored
outside the repository, under `%APPDATA%\Microsoft\UserSecrets`):

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
dotnet user-secrets set --project src/PublicApi "Maxio:Environment" "$MAXIO_ENVIRONMENT"
```

## Running and verifying

```bash
# from the repository root
DOTNET_ROLL_FORWARD=Major dotnet run --project src/PublicApi --launch-profile PublicApi
```

(The repo's `global.json` rolls forward to the installed SDK; `DOTNET_ROLL_FORWARD=Major`
lets the net8.0 app run on a newer ASP.NET Core runtime. When no SQL Server LocalDB is
available, set `UseOnlyInMemoryDatabase=true` — e.g. via user-secrets — so the app uses
the in-memory EF provider.)

Get a bearer token, then exercise the flow:

```bash
TOKEN=$(curl -sk -X POST https://localhost:52863/api/authenticate \
  -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  | python -c "import sys,json;print(json.load(sys.stdin)['token'])")

curl -sk https://localhost:52863/api/subscription-plans -H "Authorization: Bearer $TOKEN"

curl -sk -X POST https://localhost:52863/api/subscriptions \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"planHandle":"eshop-pro"}'

curl -sk https://localhost:52863/api/my-subscriptions -H "Authorization: Bearer $TOKEN"
```

Swagger UI is available at `https://localhost:52863/swagger` (tag: `SubscriptionEndpoints`).