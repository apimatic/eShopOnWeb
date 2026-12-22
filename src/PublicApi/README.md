# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

The `SubscriptionEndpoints` folder adds recurring-subscription billing on top of the
one-time Catalog → Basket → Order commerce flow, with [Maxio Advanced Billing](https://developers.maxio.com)
as the billing system of record. It is an additive, parallel capability — the existing
cart/checkout flow is untouched.

### Endpoints (JWT-authenticated)

All three endpoints require a bearer token from `POST /api/authenticate`. The caller's
identity comes from the token; eShopOnIdentity users are mapped to Maxio customers via a
deterministic customer reference (`eshop-user-{userName}`), so no local
userId ↔ subscription mapping needs to be persisted.

| Endpoint | Method | Description |
|---|---|---|
| `/api/subscription-plans` | GET | Lists the plans (Maxio products) in the configured product family. |
| `/api/subscriptions` | POST | Subscribes the authenticated user to the plan given by `productHandle`. Idempotent: a Maxio customer is created only if none exists, and an already in-flight subscription to the same plan is returned instead of creating a duplicate. |
| `/api/my-subscriptions` | GET | Lists the authenticated user's subscriptions (plan, price, state, next billing date). Empty list if the user has never subscribed. |

`POST /api/subscriptions` request body: `{ "productHandle": "eshop-pro" }`.

Subscriptions are created with `payment_collection_method: remittance` (invoice-based
billing), so no card capture is required at signup. Handles are used everywhere instead
of numeric IDs because Maxio reassigns IDs when a sandbox site is re-seeded.

### Configuration

Settings bind from the `Maxio:` configuration section (no values are checked into the repo):

| Key | Environment variable | Purpose |
|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio Advanced Billing API key (sent as Basic-auth username; password is the literal `x`). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Maxio site subdomain, used to derive the base URL. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Handle of the product family containing the plans. |
| `Maxio:BaseUrl` | `MAXIO_BASE_URL` | Optional override: used verbatim as the API base address instead of deriving one from the subdomain. |
| `Maxio:Environment` | `MAXIO_ENVIRONMENT` | `US` (default) derives `https://{subdomain}.chargify.com`; `EU` derives `https://{subdomain}.ebilling.maxio.com`. |
| `Maxio:PaymentCollectionMethod` | — | Defaults to `remittance`. |

For local development, credentials are loaded into .NET user-secrets for this project
(`dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" …`). If no
user-secrets/appsettings values are present, the `MAXIO_*` environment variables are
applied as a lowest-priority fallback (see `ApplyMaxioEnvironmentFallback` in
`Program.cs`).