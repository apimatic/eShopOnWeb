# Subscription billing (Maxio Advanced Billing)

Recurring subscriptions, alongside and independent of the basket/order flow. Maxio is the system of record;
nothing about customers or subscriptions is stored locally. All endpoints need a JWT from `POST /api/authenticate`
and act on the user named in the token.

| Endpoint | Result |
|---|---|
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` `{"planHandle":"..."}` | `201` when created; `200` with `alreadySubscribed: true` when the user already holds the plan |
| `GET /api/my-subscriptions` | The user's subscriptions, current ones first, ended ones included |

Errors have the body `{"StatusCode", "Message"}`: `400` malformed request, `401` no/invalid token, `404` unknown plan,
`409` identical request still in progress, `422` refused (e.g. the plan requires a payment method), `503` Maxio
unavailable or not configured. Repeating a request after any of these is safe.

## Configuration

| Key | |
|---|---|
| `Maxio:ApiKey` | **Secret.** Use user-secrets, the `Maxio__ApiKey` environment variable or a key vault |
| `Maxio:Subdomain` | The Maxio site; the API address becomes `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Handle of the product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Replaces the derived address, e.g. `https://{subdomain}.ebilling.maxio.com` for an EU-hosted site |

If these are missing the rest of the API still works and the subscription endpoints return `503`.
User-secrets are only read in the `Development` environment.

## How it works

- `SubscriptionService` (ApplicationCore) holds the subscribe logic; `MaxioBillingGateway` (Infrastructure) is the only code that knows Maxio.
- **No duplicates.** Each customer and subscription gets a reference derived from the user name (hashed), plan handle and a
  sequence number. Maxio refuses a second record with the same reference, so competing requests - even on different
  servers - produce one record, and the losers look it up and return it. The same lookup recovers a create whose response was lost.
- **Resubscribing** is possible once a subscription has ended (`canceled`, `expired`, `failed_to_create`, `trial_ended`); the next sequence number is used.
- **One subscription per plan.** A user may hold several different plans at once; switching plans is not implemented.
- **Payment.** No card is collected, so subscriptions use Maxio's `remittance` collection: Maxio invoices the customer. Plans that
  require a payment method are listed with `requiresPaymentMethod: true` and refused.
- **Renaming a user** in eShopOnWeb would detach them from their billing customer, because the reference is based on the user name.
