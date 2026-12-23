# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Recurring subscriptions sit next to the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the
system of record: plans, customers and subscriptions live in Maxio and nothing about them is stored in the
eShopOnWeb databases. Every Maxio call is written against the OpenAPI document in `/maxio-spec`.

| Endpoint | Purpose |
|----------|---------|
| `GET /api/subscription-plans` | Plans on offer: the active products of the configured Maxio product family. |
| `POST /api/subscriptions` | Subscribe the caller to a plan. Body: `{ "planHandle": "<handle>" }`. `201` when created, `200` when the caller already holds it. |
| `GET /api/my-subscriptions` | The caller's subscriptions (plan, price, state, next billing date), newest first. |

All three require the bearer token issued by `POST /api/authenticate`; the shopper is the user named by the token.

### Configuration

Settings are bound from the `Maxio` configuration section. Keep `Maxio:ApiKey` out of source control
(user-secrets in development; environment variables such as `Maxio__ApiKey` or a vault elsewhere).

| Key | Required | Meaning |
|-----|----------|---------|
| `Maxio:ApiKey` | yes | API key of the Maxio site. |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site subdomain; the API address is derived from it. |
| `Maxio:ProductFamilyHandle` | yes | Handle of the product family whose products are the plans. |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address instead of deriving one from the subdomain. |
| `Maxio:Environment` | no | Maxio hosting environment used for the derivation: `US` (default) or `EU`. |
| `Maxio:DefaultPlanHandle` | no | Plan used when `POST /api/subscriptions` names none. |
| `Maxio:PaymentCollectionMethod` | no | Defaults to `remittance` (invoice), because this API does not capture payment details. |
| `Maxio:TimeoutSeconds`, `Maxio:MaxRetries`, `Maxio:PlanCacheSeconds` | no | Per-attempt timeout (30), retries of safe requests (2), plan catalog cache (60). |

Without valid settings the application still starts and the subscription endpoints answer `503`, naming the
missing keys.

### Idempotency

A shopper is stored in Maxio under the customer reference `eshop:<user name>` and each subscription under
`eshop:<user name>:<plan handle>:<n>`. Maxio enforces uniqueness of both references, so a double-click, a retry
after a timeout, a restart, or two application instances racing each other can never produce a second customer
or a second live subscription to the same plan. Once a subscription has ended (canceled, expired), subscribing
again opens a new one (`n + 1`).

### Errors

| Status | When |
|--------|------|
| `400` | The plan is not on offer, or the body is not valid JSON. |
| `401` | Missing/invalid token, or the token's user no longer exists. |
| `422` | Maxio (or the plan's rules) refused the signup; the message says why. |
| `503` | Maxio is unreachable, rate limiting, rejecting the API key, or not configured. Safe to retry. |
