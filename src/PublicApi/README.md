# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio Subscription Billing

Recurring-subscription billing backed by [Maxio Advanced Billing](https://developers.maxio.com/) as the billing system of record. This is an additive, parallel capability to the existing one-time commerce flow (Catalog → Basket → Order); it does not replace cart/checkout.

### Endpoints (JWT-authenticated)

| Endpoint | Description |
|---|---|
| `GET /api/subscription-plans` | Lists the subscribable plans (Maxio products) in the configured product family, with price, interval and currency. |
| `POST /api/subscriptions` | Subscribes the caller to a plan (`{ "planHandle": "eshop-pro" }` or `{ "planId": 7130993 }`). Ensures a Maxio customer exists for the caller (idempotent — keyed on the user's identity id as the Maxio customer reference), then creates the subscription in Maxio. If the caller already has a live subscription to the plan, that subscription is returned with `alreadySubscribed: true` instead of creating a duplicate. |
| `GET /api/my-subscriptions` | Lists the caller's subscriptions (including canceled ones) as recorded in Maxio. |

### Configuration

All settings bind from the `Maxio` configuration section — no values are hard-coded:

| Key | Env var source | Notes |
|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Basic-auth username (password is the literal `x`, per Maxio). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; base URL derived as `https://{subdomain}.chargify.com` (US) or `https://{subdomain}.ebilling.maxio.com` (EU). |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family containing the plans. Plans are resolved by handle (stable) rather than numeric id (reassigned on re-seed). |
| `Maxio:BaseUrl` | — | Optional override: used verbatim as the API base address instead of deriving one from the subdomain. |
| `Maxio:Environment` | `MAXIO_ENVIRONMENT` | `US` (default) or `EU`. |

Load credentials with .NET user-secrets (never commit values):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

### Implementation notes

- `src/PublicApi/Maxio/` — `MaxioClient` (typed `HttpClient`, JSON, Basic-auth), `MaxioOptions`, models. Every endpoint/request shape was verified against the Maxio developer portal and the live sandbox API.
- `src/PublicApi/SubscriptionEndpoints/` — the three endpoints plus `SubscriptionBillingService` (identity → Maxio customer → subscription orchestration).
- Subscriptions are created with `payment_collection_method: "remittance"`. With the site default (`automatic`), Maxio rejects signup when a positive balance has no payment method on file (422 "No payment method was on file for the $X balance"); remittance bills by invoice and lets the seeded no-card plans subscribe without card capture / 3-DS.
- Idempotency: Maxio enforces customer-reference uniqueness (a concurrent-create race re-reads the winner's customer), and an existing live subscription to the same plan is returned rather than duplicated. Maxio's optional server-side "uniqueness token" duplicate prevention was not used because its request contract could not be verified from an available Maxio source.

