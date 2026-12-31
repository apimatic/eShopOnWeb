# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription endpoints (Maxio Advanced Billing)

Recurring subscriptions sit alongside the one-time basket/order flow. All three endpoints need a bearer token from `POST /api/authenticate`; the shopper is always taken from the token.

| Endpoint | Result |
|---|---|
| `GET /api/subscription-plans` | Plans in the configured product family, cheapest first |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | `201` for a new subscription, `200` with the existing one if already subscribed to that plan |
| `GET /api/my-subscriptions` | The caller's subscriptions in every state, newest first |

Errors use the usual `{ StatusCode, Message }` body: `400` no plan given, `404` unknown plan, `422` plan cannot be subscribed to (e.g. it requires a card), `503` Maxio unreachable or not configured. The cause of a `503` is only in the log.

### Configuration

| Key | |
|---|---|
| `Maxio:ApiKey` | Required. Secret |
| `Maxio:Subdomain` | Required unless `BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | Required. Family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Replaces `https://{Subdomain}.chargify.com`; EU-hosted sites need `https://{Subdomain}.ebilling.maxio.com` |

For local development, keep them in user-secrets (from this folder, in a POSIX shell):

    dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
    dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
    dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"

User-secrets only load in the `Development` environment. Elsewhere supply `Maxio__ApiKey` etc. as environment variables or from a secret store. Without them only these endpoints are affected.

### How it works

- **Maxio is the only store.** Its customers and subscriptions carry a `reference` derived from the user name (and plan). Maxio requires references to be unique, so double-clicks, retries and multiple app instances cannot create duplicates, and nothing is lost on restart. `CreateOrFindAsync` in `MaxioSubscriptionBillingService` looks a resource up by reference whenever creating it fails.
- **One live subscription per plan.** Different plans can be held at once. After a subscription ends, the shopper can subscribe to that plan again.
- **No card is collected**, so subscriptions are created with invoice (`remittance`) collection and Maxio invoices the shopper. Plans marked as requiring a payment method are listed with `requiresPaymentMethod: true` and refused.
