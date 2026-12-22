# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription Billing (Maxio Advanced Billing)

This project also exposes an **additive** recurring-subscription capability backed by
[Maxio Advanced Billing](https://docs.maxio.com/) as the billing system of record. It is a
parallel capability to the existing one-time Catalog → Basket → Order commerce; it does not
replace the cart/checkout flow.

### Endpoints

All three endpoints are JWT-authenticated (the caller's identity comes from the bearer token),
following the same `MinimalApi.Endpoint` conventions as the catalog endpoints.

| Method | Route | Purpose |
|--------|-------|---------|
| `GET`  | `/api/subscription-plans` | Lists the available plans (Maxio products) and add-on components in the configured product family. |
| `POST` | `/api/subscriptions` | Ensures a Maxio customer exists for the caller and subscribes them to a plan. **Idempotent** — re-subscribing to the same plan returns the existing subscription instead of creating a duplicate. |
| `GET`  | `/api/my-subscriptions` | Lists the caller's subscriptions (plan, price, state, next billing date) from Maxio. |

`POST /api/subscriptions` accepts an optional JSON body `{ "productHandle": "..." }`. When the
handle is omitted, the first available plan in the product family is used.

### How the user → Maxio mapping works

The caller's Maxio customer is keyed off a **stable reference** derived from the authenticated
user's name (their e-mail in eShopOnWeb): `eshopweb:<userName>`. Subscriptions use a
deterministic reference `eshopweb:<userName>::<productHandle>`. Because Maxio enforces reference
uniqueness, a double-click (or any duplicate request) converges on a single subscription rather
than creating two. Maxio is the source of truth for this mapping, so it survives application
restarts even when the eShopOnWeb database is the ephemeral in-memory provider.

### Configuration

Settings are bound from the `Maxio:` configuration section. **No credential values are stored in
the repository** — supply them out-of-band via .NET user-secrets (or environment-specific
configuration). The keys are:

| Key | Source env var | Purpose |
|-----|----------------|---------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Billing API key (HTTP Basic username; password is the literal `X`). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; used to derive the base URL. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family (handle or id) containing the plans. |
| `Maxio:BaseUrl` | — | Optional override. When set, used verbatim as the API base address instead of deriving `https://<Subdomain>.chargify.com`. |

Example (values come from your environment; never commit them):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

### Payment method

The seeded plans do not require a card on file. When the site's default (automatic) collection
cannot charge without a payment method, the integration automatically re-enrolls the subscription
using **remittance** (invoice) collection so subscribe works without card capture / 3-DS. Plans
that genuinely require a card are not retried this way — the error is surfaced to the caller.

