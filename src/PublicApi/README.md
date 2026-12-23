# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

`SubscriptionEndpoints/` adds recurring subscriptions alongside the one-time Catalog → Basket → Order flow. [Maxio Advanced Billing](https://developers.maxio.com/http/advanced-billing-api) is the system of record: plans, customers and subscriptions live in Maxio and nothing is stored in the eShopOnWeb databases.

All three endpoints require a bearer token from `POST api/authenticate`; the subscriber is always the token's user.

| Endpoint | Purpose | Responses |
| --- | --- | --- |
| `GET api/subscription-plans` | Plans on sale: the non-archived products of the configured Maxio product family, cheapest first. | `200` |
| `POST api/subscriptions` with `{"planHandle": "<handle>"}` | Subscribe the caller. Returns plan, price, state and next billing date. | `201` created · `200` already subscribed (`alreadySubscribed: true`, nothing created) · `400` no plan named · `404` plan not on sale · `422` Maxio refused the signup (its reason is in `Message`) |
| `GET api/my-subscriptions` | The caller's subscriptions, newest first, including ended ones (`isCurrent: false`). | `200` |

Any of them answers `503` with a `Retry-After` header when Maxio is unreachable, overloaded or not configured; errors use the same `{"StatusCode", "Message"}` body as the rest of the API.

### Configuration

Settings are bound from the `Maxio` section. None has a usable default and no value belongs in this repository: use user-secrets in development and environment variables (`Maxio__ApiKey`, ...) elsewhere.

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key of the Maxio site (secret). |
| `Maxio:Subdomain` | yes, unless `BaseUrl` is set | Site subdomain; the API base address becomes `https://{Subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | yes | Handle of the product family whose products are sold as plans. |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address instead of deriving one from the subdomain. |
| `Maxio:Environment` | no | `US` (default) or `EU`; an EU-hosted site resolves to `https://{Subdomain}.ebilling.maxio.com`. |

```powershell
# from the repository root; values come from your environment, never from a file in the repo
dotnet user-secrets set "Maxio:ApiKey" "$env:MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$env:MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$env:MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Without these settings the API still starts (a warning is logged) and only the subscription endpoints are unavailable.

### How it works

- **Identity.** The shopper's user name - the buyer id that baskets and orders already use - is sent to Maxio as the customer `reference`. Maxio keeps customer references unique, so a shopper maps to exactly one Maxio customer, and the link survives application restarts and database resets.
- **Idempotency.** Maxio has no idempotency key for creating subscriptions, so a repeated `POST api/subscriptions` is made safe in three layers: requests for the same shopper are serialised in-process; a shopper who already holds a subscription to the plan that has not ended gets that subscription back; and each subscription is created with a deterministic `reference` (`eshop-{customerId}-{planHandle}-{n}`) which Maxio also keeps unique, so a request racing on another instance, or a retry after a timeout, cannot create a duplicate. A shopper can subscribe to a plan again once the previous subscription has ended (`canceled`, `expired`, `trial_ended`, `failed_to_create`).
- **Payment.** No card is captured, so subscriptions are created with `payment_collection_method: remittance`: Maxio invoices the customer each period. (With automatic collection Maxio rejects a signup to a priced plan that has no payment method on file.)
- **Resilience.** Calls to Maxio have a 20 s per-attempt and 50 s overall timeout, a circuit breaker, and are limited to 4 at a time (Maxio's per-site concurrency limit). Reads are retried on transient failures; writes are never repeated automatically.

Maxio calls used: List Products for Product Family, Read Customer by Reference, Create Customer, List Customer Subscriptions, Find Subscription (by reference) and Create Subscription.
