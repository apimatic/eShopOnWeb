# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive, parallel capability to the one-time catalog/basket/order flow. Maxio is the
billing system of record; eShopOnWeb never stores subscription state locally.

All three endpoints require a JWT bearer token from `POST /api/authenticate`:

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Active plans in the configured Maxio product family |
| `POST` | `/api/subscriptions` | Subscribe the token's user: `{ "planHandle": "eshop-pro" }` |
| `GET` | `/api/my-subscriptions` | The token's user's subscriptions, with state and next billing date |

The subscribe response echoes plan name, price, state, and `nextBillingAt`
(Maxio's `current_period_ends_at`). `createdNow: false` means a repeated request
returned the subscription created by the first one.

### Configuration

Never put credential values in this repository. Load them from the environment into
.NET user-secrets (outside the repo):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Bound settings (exact keys): `Maxio:ApiKey`, `Maxio:Subdomain`,
`Maxio:ProductFamilyHandle`, `Maxio:BaseUrl`. `Maxio:BaseUrl` is optional; when set it
is used verbatim as the API base address. Otherwise the base address is derived from
the subdomain and `MAXIO_ENVIRONMENT` (`US` → `https://{site}.chargify.com`,
`EU` → `https://{site}.ebilling.maxio.com`). Product IDs are never hard-coded: plans
are resolved by handle from `GET /product_families/handle:{handle}/products.json`.

### Idempotency and payment

A Maxio customer is found by a stable reference derived from the user name, and a
subscription by a stable reference derived from user + plan. A process-wide per-user
lock, Maxio's unique references, and a fresh top-level `uniqueness_token` on each POST
prevent double-clicks from creating duplicates. No card data is collected; subscriptions
use invoice collection (`payment_collection_method: remittance`). Plans that require a
payment method are rejected with HTTP 400.

With `UseOnlyInMemoryDatabase=true`, identity data is ephemeral between restarts, but
the user ↔ Maxio customer/subscription mapping is stored in Maxio references, so it
survives an app restart.
