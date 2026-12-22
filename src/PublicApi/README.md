# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring-subscription billing is provided by **Maxio Advanced Billing** as an additive,
parallel capability to the one-time Catalog → Basket → Order commerce flow. Maxio is the
billing system of record: customers and subscriptions live in Maxio, keyed by a stable
`reference` value derived from the eShopOnWeb user name (`eshop-{userName}`) — there is no
local mapping table to keep in sync.

All three endpoints are JWT-authenticated; the caller's identity comes from the token
(obtain one from `POST /api/authenticate`).

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/subscription-plans` | Lists the subscribable plans (products) in the configured Maxio product family. |
| POST | `/api/subscriptions` | Enrolls the caller in a plan. Body: `{ "productHandle": "eshop-pro" }` (optional — defaults to the first available plan). Idempotent: an existing live subscription to the same plan is returned (`alreadyExisted: true`) instead of creating a duplicate. |
| GET | `/api/my-subscriptions` | Lists all subscriptions belonging to the caller's Maxio customer (plan, price, state, next billing date). |

### How it works

- **Customer idempotency** — `POST /customers.json` carries a deterministic
  `uniqueness_token` (Maxio rejects duplicate submissions within 60 minutes with 409) and a
  stable `reference`. Lookups use `GET /customers/lookup.json?reference=…`; any
  race/"reference taken" conflict is resolved by re-looking-up, so a double-click never
  creates two customers.
- **Subscription idempotency** — before creating, the customer's existing subscriptions are
  listed (`GET /customers/{id}/subscriptions.json`) and a live subscription
  (`active`/`trialing`/`pending`/`assessing`/`paused`) to the same plan is returned as-is.
  Creation also uses a deterministic `uniqueness_token`; on a 409 the service re-checks for
  a live subscription and only retries with a fresh token if none exists.
- **No card capture** — if the site requires a payment method for automatic collection
  (sandbox plans may), creation transparently falls back to invoice (`remittance`)
  collection so subscribe works without card capture / 3-DS.
- **Configuration** — bound from the `Maxio:` section: `Maxio:ApiKey`, `Maxio:Subdomain`,
  `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl` (used verbatim instead of
  deriving `https://{Subdomain}.chargify.com`). Values are supplied via .NET user-secrets /
  environment and are never committed. The app starts fine without Maxio configured; a
  clear configuration error is returned only when the endpoints are used.

Implementation lives in `Infrastructure/Maxio` (`MaxioBillingClient`,
`MaxioSubscriptionService`, `MaxioOptions`) behind `ApplicationCore`'s
`IMaxioBillingService`, registered in `Infrastructure/Dependencies.cs`.