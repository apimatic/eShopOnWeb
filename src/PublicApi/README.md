# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Recurring subscriptions, alongside the one-time basket and order flow, with [Maxio Advanced Billing](https://www.maxio.com) as the system of record. All endpoints need a bearer token from `POST /api/authenticate` and act on the user it belongs to.

| Endpoint | Purpose |
|----------|---------|
| `GET /api/subscription-plans` | Plans on offer: the products of the configured Maxio product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribes the caller. `201` when created, `200` with `alreadySubscribed: true` when the caller already has the plan |
| `GET /api/my-subscriptions` | The caller's subscriptions, including ended ones |

Errors: `400` missing plan or malformed body, `401` no valid token, `404` unknown plan, `422` refused by the billing rules, `503` Maxio unreachable or not configured. Repeating a subscribe request is always safe.

### Configuration

| Key | |
|-----|---|
| `Maxio:ApiKey` | Required. Keep it in user secrets or the environment (`Maxio__ApiKey`), never in a settings file |
| `Maxio:Subdomain` | The site's subdomain, required unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | Required. Product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Used as is instead of `https://{Subdomain}.chargify.com`, e.g. `https://{site}.ebilling.maxio.com` for a site in the EU environment |

Without these settings the rest of the API works normally and the subscription endpoints answer `503`.

### How it works

- Nothing about subscriptions is stored locally. The Maxio customer `reference` is derived from the user name, and the subscription `reference` from the customer, the plan and the subscription it follows, if any. Maxio accepts a reference only once, so double-clicks, retries and concurrent requests to several instances cannot create duplicates.
- A shopper can hold several plans, but each only once. A subscription in a problem state such as `past_due` still counts; one that was canceled or has expired does not.
- No payment method is captured, so subscriptions are created with `remittance` collection: Maxio invoices the shopper. Plans marked `requiresPaymentMethod` are listed but refused.
- The code is in `SubscriptionEndpoints` here, `SubscriptionService` in ApplicationCore, and `Billing/Maxio` in Infrastructure.
