# Subscription endpoints (Maxio Advanced Billing)

Recurring-subscription billing, additive to the one-time Catalog → Basket → Order flow.
[Maxio Advanced Billing](https://developers.maxio.com/) is the system of record: eShopOnWeb stores
no subscription state of its own, so the flow behaves the same after a restart, on the in-memory
database, or on another instance.

## Endpoints

All three require a bearer token from `POST api/authenticate`; the caller's identity comes from the token.

| Endpoint | Purpose | Responses |
| --- | --- | --- |
| `GET api/subscription-plans` | Plans (products) of the configured product family, cheapest first. | `200` |
| `POST api/subscriptions` | Subscribe the caller to a plan. Body: `{ "planHandle": "<handle>" }`, optionally `firstName` / `lastName` for the billing record. | `201` enrolled · `200` already enrolled (same subscription returned, `created: false`) · `400` invalid body · `404` unknown plan · `422` refused by billing |
| `GET api/my-subscriptions` | The caller's subscriptions, read live from Maxio, newest first. | `200` |

Every endpoint answers `401` without a valid token and `503` when Maxio is unreachable or not
configured. Errors use the API's usual `{ "StatusCode": ..., "Message": ... }` body.

## Configuration

Bound from the `Maxio` section. Keep the API key out of the repository — use user-secrets locally
and environment variables (`Maxio__ApiKey`, ...) or a secret store when deployed.

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key (sent as the Basic-auth user name). |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site subdomain; the API address is derived from it. |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are offered as plans. |
| `Maxio:BaseUrl` | no | When set, used verbatim as the API base address instead of deriving one. |
| `Maxio:Environment` | no | `US` (default) or `EU` hosting region, used only when deriving the address. |
| `Maxio:PaymentCollectionMethod` | no | Collection method for new subscriptions. Default `remittance`. |
| `Maxio:PlanCacheSeconds` | no | Plan catalog cache lifetime. Default `60`; `0` disables. |

```powershell
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

Settings are validated on first use, not at startup: without them the API still starts (a warning
is logged) and only the subscription endpoints answer `503`.

## How it works

- **Customer.** The Maxio customer `reference` is the eShopOnWeb buyer id — the Identity user name,
  the same key baskets and orders use. Maxio allows one customer per reference, so "look up by
  reference, create if missing" can never yield two customers; a create that loses a race is
  rejected and the winner's record is used.
- **Subscription.** Before creating, the buyer's Maxio subscriptions are checked: a live
  subscription to the plan is returned as-is. New subscriptions carry a deterministic `reference`
  (`eshop:{customerId}:{planHandle}:{id of the buyer's last ended subscription to that plan}`),
  which Maxio also keeps unique — so concurrent requests, even on different instances, create
  exactly one. Once a subscription is canceled or expired the buyer can subscribe again.
- **Double-click.** Requests for the same buyer are additionally serialised in-process, so the
  second click simply sees the first one's result.
- **Payment.** eShopOnWeb does not capture cards for subscriptions, so plans are enrolled with
  Maxio's `remittance` (invoice) collection method, which needs no payment profile. A plan that is
  configured to require a payment method is refused with `422` rather than enrolled around it.
- **Failure handling.** Reads are retried on transient faults (timeouts, 429, 5xx) with backoff;
  writes are never replayed by the transport — a retried subscribe is safe because of the above.
  A circuit breaker and per-attempt/total timeouts bound how long a request can hang on Maxio.
  The API key and buyer identifiers are never logged.

## Code map

| Layer | Where |
| --- | --- |
| Flow and idempotency rules | `ApplicationCore/Services/SubscriptionService.cs` |
| Billing port and models | `ApplicationCore/Interfaces/ISubscriptionBillingGateway.cs`, `ApplicationCore/Subscriptions/` |
| Maxio HTTP client, settings, DI | `Infrastructure/Billing/Maxio/` |
| HTTP endpoints | this folder |
| Tests | `tests/UnitTests/**/Subscription*`, `tests/UnitTests/Infrastructure/Billing/`, `tests/PublicApiIntegrationTests/SubscriptionEndpoints/` (runs the API against an in-memory fake of Maxio) |
