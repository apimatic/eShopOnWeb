# Maxio (Advanced Billing) Subscription Integration

Recurring-subscription billing for eShopOnWeb, with **Maxio Advanced Billing** (formerly
Chargify) as the billing system of record. This is an additive, parallel capability: the
existing one-time commerce flow (Catalog → Basket → Order) is untouched.

## Layout

| Piece | Responsibility |
|-------|----------------|
| `MaxioOptions` | Binds the `Maxio:` configuration section (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`) and resolves the API base address from the OpenAPI spec's server template (`https://{site}.chargify.com`) unless `BaseUrl` overrides it. |
| `MaxioClient` / `IMaxioClient` | Typed HTTP client built strictly against the Maxio OpenAPI specification in `maxio-spec/` (the authoritative contract): Basic auth (API key as username, `x` as password), snake_case JSON, single-key response envelopes, flattened `errors` bodies. |
| `MaxioSubscriptionService` | Orchestrates the flow: plan listing (family-scoped, cached), idempotent customer creation, idempotent subscription, and "my subscriptions". |
| `MaxioServiceCollectionExtensions` | `AddMaxioBilling(configuration)` — DI registration with `MAXIO_*` environment variable fallbacks. |

## Maxio API operations used (all from `maxio-spec/maxio/openapi.yaml`)

| Spec operation | Endpoint | Used for |
|----------------|----------|----------|
| `readCustomerByReference` | `GET /customers/lookup.json?reference=…` | Idempotent customer lookup (404 = not found) |
| `createCustomer` | `POST /customers.json` | Ensure a Maxio customer exists for the eShopOnWeb user |
| `listProducts` | `GET /products.json` (paginated) | Plans = products of the configured product family (the spec offers no family filter, so filtering is client-side) |
| `listCustomerSubscriptions` | `GET /customers/{customer_id}/subscriptions.json` | Duplicate-subscribe prevention and "my subscriptions" |
| `createSubscription` | `POST /subscriptions.json` | Enroll the customer in a plan (`product_handle` + `customer_reference`) |

## Idempotency (double-click safety)

* **Customer** — every eShopOnWeb user maps to a deterministic Maxio customer
  reference (`eshop-user-{identityUserId}`). Maxio enforces reference uniqueness, so
  lookup-first creation can never produce two customers; if a concurrent create wins the
  race (HTTP 422), the winner's customer is re-fetched and reused.
* **Subscription** — before creating, the customer's existing subscriptions are listed;
  if a live (non-canceled/expired/failed/trial-ended) subscription to the same plan
  exists, it is returned instead of creating a duplicate. A per-(user, plan) in-process
  semaphore serializes concurrent subscribes, closing the check-then-create window.
  Created subscriptions carry a traceable reference (`eshop-sub-{userId}-{productHandle}`).

## Payment method at signup

The seeded eShop plans require no payment method (no card capture / 3-D Secure). If the
Maxio site still refuses to capture the initial balance without a payment method on file
(HTTP 422 "No payment method was on file…"), the service retries the creation with
`next_billing_at` set to one full billing interval in the future (spec:
`Create-Subscription.yaml`), so the subscription activates immediately and the first
charge lands at the start of the next period.

## Configuration

Bind from the `Maxio:` section — no values are hard-coded or committed anywhere:

| Key | Environment fallback | Meaning |
|-----|----------------------|---------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | API key (Basic-auth username) |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; base address derives from it |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family containing the plans |
| `Maxio:BaseUrl` | `MAXIO_BASE_URL` | Optional: used verbatim instead of deriving from the subdomain |

For local development, store the credentials in **.NET user-secrets** (never in the repo):

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "<from env MAXIO_API_KEY>"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "<from env MAXIO_SITE_SUBDOMAIN>"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "<from env MAXIO_DEFAULT_PRODUCT_FAMILY>"
```

## Exposed by PublicApi

* `GET /api/subscription-plans` — plans of the configured family (JWT required)
* `POST /api/subscriptions` — subscribe the JWT caller to a plan (idempotent)
* `GET /api/my-subscriptions` — the JWT caller's subscriptions

See `src/PublicApi/SubscriptionEndpoints/` for the endpoint implementations.