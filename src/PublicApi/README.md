# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Besides the one-time Catalog → Basket → Order flow, the PublicApi lets a logged-in shopper take out a
recurring subscription. [Maxio Advanced Billing](https://www.maxio.com/) is the billing system of record:
plans, customers and subscriptions live in Maxio and are never copied into the eShopOnWeb databases.

| Endpoint | Purpose |
|----------|---------|
| `GET /api/subscription-plans` | The plans a shopper can subscribe to (the products of the configured Maxio product family). |
| `POST /api/subscriptions` | Subscribe the caller to a plan: `{ "planHandle": "<handle>" }` (`firstName` / `lastName` optional). |
| `GET /api/my-subscriptions` | The caller's subscriptions - live ones first - with plan, price, state and next billing date. |

All three require the JWT issued by `POST /api/authenticate` (`Authorization: Bearer <token>`). The
caller's identity is taken from the token only.

### Configuration

Settings are bound from the `Maxio` configuration section. None has a usable default and none belongs in a
file in this repository: use [user-secrets](https://learn.microsoft.com/aspnet/core/security/app-secrets)
in development and environment variables (`Maxio__ApiKey`, ...) or a secret store elsewhere.

| Key | Required | Meaning |
|-----|----------|---------|
| `Maxio:ApiKey` | yes | API key of the Maxio site (secret). |
| `Maxio:Subdomain` | yes, unless `BaseUrl` is set | Subdomain of the Maxio site; the API address is derived from it. |
| `Maxio:ProductFamilyHandle` | yes | Handle of the product family whose products are offered as plans. |
| `Maxio:BaseUrl` | no | When set, used verbatim as the API base address instead of the one derived from the subdomain. |
| `Maxio:Environment` | no | `US` (default) or `EU` - which Maxio hosting region the subdomain lives in. |
| `Maxio:PaymentCollectionMethod` | no | `remittance` (default), `invoice`, `prepaid` or `automatic`; empty = site default. See below. |
| `Maxio:TimeoutSeconds` | no | Per-request timeout, default 30. |
| `Maxio:MaxConcurrentRequests` | no | Requests in flight to Maxio from this process, default 4 (Maxio's per-site concurrency limit). |
| `Maxio:MaxReadRetries` | no | Retries of a failed read, default 2. Writes are never retried blindly. |
| `Maxio:PlanCacheSeconds` | no | How long the plan catalog is cached in memory, default 30; 0 disables. |

```powershell
# from the repository root - values come from your environment, never from a file
dotnet user-secrets set "Maxio:ApiKey" "$env:MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$env:MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$env:MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
dotnet user-secrets set "Maxio:Environment" "$env:MAXIO_ENVIRONMENT" --project src/PublicApi   # optional, US is the default
```

User-secrets are only read in the `Development` environment. When Maxio is not configured the rest of the
API works as before and the three subscription endpoints answer `503`.

### How it behaves

* **Handles, not ids.** Plans and the product family are addressed by handle; Maxio's numeric ids change
  when a site is re-seeded and are never stored or configured.
* **Who is the customer.** The Maxio customer `reference` is the eShopOnWeb user name (lower-cased) - the
  same buyer identity baskets and orders are keyed on. Because the link lives in Maxio, it survives
  restarts and a wiped (or in-memory) local database.
* **Subscribing is idempotent.** One live subscription per plan per shopper. `POST /api/subscriptions`
  answers `201` with `"created": true` the first time and `200` with `"created": false` and the same
  subscription afterwards. A double click cannot create a second customer or subscription:
  1. requests of one shopper are serialized inside the API process;
  2. Maxio accepts only one customer per `reference` - a request that loses that race adopts the winner;
  3. the shopper's subscriptions are read before enrolling;
  4. the create call carries a deterministic Maxio `uniqueness_token`, so two API instances racing each
     other cannot both create - the loser gets `409` from Maxio and reads the winner's subscription back.
* **No card data.** The API never captures a payment method, so subscriptions are created with
  `payment_collection_method: remittance`: Maxio issues an invoice at signup and at each renewal instead
  of charging a card. Use `Maxio:PaymentCollectionMethod` to change that (sites on Maxio's legacy
  Statements architecture need `invoice`).
* **Failures.** Maxio is never retried blindly after a write; a timed-out create is looked up before an
  error is reported.

| Status | When |
|--------|------|
| `400` | `planHandle` missing, or the body is not valid JSON. |
| `401` | No / invalid bearer token, or the token's user no longer exists. |
| `404` | The plan is not part of the configured product family. |
| `409` | An identical subscribe request is still being processed. |
| `422` | Maxio refused the request; its message is relayed. |
| `502` | Maxio rejected the store's credentials or answered unexpectedly (operator problem). |
| `503` | Maxio is unreachable, throttling (`Retry-After` is set) or not configured. |

Errors use the API's usual `{"StatusCode": ..., "Message": "..."}` body.

### Where the code is

| Layer | Location |
|-------|----------|
| Endpoints, DTOs, caller identity | `src/PublicApi/SubscriptionEndpoints` |
| Use cases and idempotency (`SubscriptionService`), billing port (`IBillingGateway`) | `src/ApplicationCore/Services`, `src/ApplicationCore/Interfaces`, `src/ApplicationCore/Subscriptions` |
| Maxio REST client and settings | `src/Infrastructure/Billing/Maxio` |
| Tests | `tests/UnitTests/ApplicationCore/Services`, `tests/UnitTests/Infrastructure/Billing`, `tests/PublicApiIntegrationTests/SubscriptionEndpoints` |

The tests never call Maxio: the API-level tests run the real endpoints against an in-memory fake Maxio.
