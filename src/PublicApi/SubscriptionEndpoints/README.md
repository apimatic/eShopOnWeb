# Subscription billing (Maxio Advanced Billing)

Recurring-subscription billing for eShopOnWeb, with **Maxio Advanced Billing** as the billing
system of record. This is an **additive, parallel** capability: the existing one-time
Catalog → Basket → Order commerce flow is untouched.

A logged-in shopper browses the available plans, subscribes to one, and sees it reflected in their
account. Maxio creates the customer and the subscription; eShopOnWeb stores no billing state of its
own, so there is nothing to keep in sync and nothing lost when the database is ephemeral.

## Endpoints

All three are JWT-authenticated (`Authorization: Bearer <token>`) and take the caller's identity
from the verified token, never from the request body.

| Method | Route | Purpose |
|--------|-------|---------|
| `GET` | `/api/subscription-plans` | Lists the plans in the configured Maxio product family |
| `POST` | `/api/subscriptions` | Subscribes the caller to a plan — body `{ "planHandle": "eshop-pro" }` |
| `GET` | `/api/my-subscriptions` | Lists the caller's subscriptions, terminated ones included |

`POST /api/subscriptions` answers `201 Created` with the plan, price, state and next billing date.

## Configuration

Settings bind from the `Maxio:` configuration section:

| Key | Environment variable | Notes |
|-----|----------------------|-------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Site API key. Sent as the username of Maxio's HTTP Basic credentials |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | API host is derived as `https://{Subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Handles are stable; Maxio reassigns numeric ids on re-seed |
| `Maxio:BaseUrl` | `MAXIO_BASE_URL` | Optional. When set, used verbatim instead of deriving a host from the subdomain |

**No credential value is stored in this repository.** Supply them either as the environment
variables above (they are mapped onto the `Maxio:` keys at startup) or through .NET user-secrets:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

When Maxio is not configured the host still starts; the subscription endpoints answer `503` with an
explanatory message rather than failing opaquely.

## How idempotency works

A double-click must never produce two Maxio customers or two subscriptions for one plan.

* **Customer** — the Maxio customer `reference` is derived deterministically from the shopper
  (`eshop-cust-<shopper>`), and Maxio enforces uniqueness on `reference`. The shopper is looked up
  by reference before anything is created, and a rejected create is recovered by reading the
  customer back.
* **Subscription** — the create carries a `uniqueness_token` derived from the shopper and the plan.
  A repeat submission is rejected by Maxio with `409`, and the service reads back the subscription
  the first attempt created. If the read-back finds nothing live (an earlier attempt was rejected by
  validation), it retries once with a fresh token.
* Before creating, an existing non-terminated subscription for that plan is returned as-is.

Maxio is the source of truth throughout: nothing is cached locally, so a restart changes nothing.

## Design notes

* The Maxio adapter lives in `src/Infrastructure/Maxio` — `MaxioClient` is the HTTP transport,
  `MaxioSubscriptionService` the flow, `MaxioOptions` the configuration. Only the API layer uses it,
  so it is kept as one cohesive adapter rather than split across ApplicationCore and Infrastructure.
* Subscriptions are created with `payment_collection_method: remittance`. eShopOnWeb's subscribe
  flow never captures a payment method, and under Maxio's default `automatic` collection it would
  try to charge a card at signup and reject the subscription.
* Plans are addressed by **handle**, never by numeric id, because Maxio reassigns ids on re-seed.
  A plan whose handle is not in the configured family is rejected rather than subscribed to.
* Transient Maxio failures (5xx, timeouts, 429) are retried; this is safe for the data-changing
  calls precisely because each carries a `uniqueness_token`.

## Verifying the Maxio contract

The integration is written against the official Maxio Advanced Billing API:

* <https://developers.maxio.com/http/getting-started/authentication> — HTTP Basic with the API key
  as the username and `X` as the password; host `https://{subdomain}.chargify.com`; `.json` resource
  paths.
* <https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription>
  — `POST /subscriptions.json`, addressed by `product_handle` and `customer_reference`.
* <https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/create-customer>
  — `POST /customers.json`; `reference` must be unique per customer.
* <https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/read-customer-by-reference>
  — `GET /customers/lookup.json?reference=…`.
* <https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention> —
  `uniqueness_token` on any data-changing request; `409` on a replay.