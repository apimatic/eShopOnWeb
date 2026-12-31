# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time basket/checkout flow, with [Maxio Advanced Billing](https://developers.maxio.com) as the system of record. All endpoints require a bearer token from `POST /api/authenticate`; the shopper is always the token's user.

| Endpoint | Purpose |
|---|---|
| `GET /api/subscription-plans` | Plans in the configured product family (cached for 30 seconds) |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe. `201` when created, `200` with the existing subscription when already subscribed to that plan |
| `GET /api/my-subscriptions` | The caller's subscriptions, newest first |

Errors: `400` missing plan handle, `401` no valid token, `404` unknown plan, `422` rejected by Maxio (with its reason), `503` Maxio unreachable or not configured.

### Configuration

| Key | |
|---|---|
| `Maxio:ApiKey` | API key. Keep it in user secrets or the environment (`Maxio__ApiKey`), never in this repository |
| `Maxio:Subdomain` | Site subdomain, giving `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | The product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Replaces the derived address, e.g. `https://{subdomain}.ebilling.maxio.com` for EU-hosted sites |

### Behavior worth knowing

- **Idempotency** relies on references that Maxio keeps unique: `eshoponweb:{user name}` for customers and `eshoponweb:{user name}:{plan handle}:{n}` for subscriptions. Nothing is stored locally, so it holds across retries, restarts and app instances. `n` increases when a shopper subscribes again after an earlier subscription ended.
- It applies **per plan**: a shopper can hold subscriptions to two different plans at once.
- **No card is captured.** Plans that need no payment method are created with `remittance` collection, meaning Maxio issues invoices instead of charging a card. Plans that do require one (`requiresPaymentMethod`) are rejected by Maxio with `422`.
