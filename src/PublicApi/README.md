# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

The `SubscriptionEndpoints` folder adds recurring-subscription billing on top of the
catalog/basket/order flow. The billing system of record is **Maxio Advanced Billing**
(Billing API); eShopOnWeb stays the system of engagement and maps its users to Maxio
customers via a deterministic customer reference (`eshop-user-{username}`).

All endpoints are JWT-authenticated (same bearer token as the rest of this API, obtained
from `POST /api/authenticate`):

| Endpoint | Description |
|---|---|
| `GET /api/subscription-plans` | Lists the subscribable plans (products) in the configured Maxio product family: handle, name, price (cents), interval. |
| `POST /api/subscriptions` | Subscribes the authenticated user to a plan. Body: `{"planHandle": "<handle>"}` (optional — defaults to the demo catalog's default target, `eshop-pro`). Idempotent per user + plan: a repeated request returns the existing subscription instead of creating a duplicate. Returns plan, price, state and next billing date. |
| `GET /api/my-subscriptions` | Lists all subscriptions belonging to the authenticated user (empty until the user has subscribed). |

### Configuration

Settings are bound from the `Maxio:` configuration section — no credential values belong
in this repository. Provide them via .NET user-secrets (`dotnet user-secrets set --project
src/PublicApi "Maxio:ApiKey" ...`) or environment variables (`Maxio__ApiKey`, etc.):

| Key | Purpose |
|---|---|
| `Maxio:ApiKey` | Maxio API key (HTTP Basic username; the password is always `X`). |
| `Maxio:Subdomain` | Maxio site subdomain; the API base address is derived as `https://{Subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | Handle of the product family that holds the plans (e.g. `eshop-subscribe`). |
| `Maxio:BaseUrl` | Optional override — when set, used verbatim as the API base address instead of deriving one from the subdomain. |

### How idempotency is guaranteed

1. Customers are keyed by a deterministic reference; Maxio allows at most one customer per
   reference, and a lost create race (422) is resolved by re-looking up the customer.
2. Before enrolling, the user's existing subscriptions are listed; a live subscription to
   the requested plan is returned as-is.
3. Subscription creation carries a deterministic `uniqueness_token`, so near-simultaneous
   duplicates are rejected by Maxio's duplicate prevention (409) and reconciled by
   re-listing subscriptions (see `MaxioSubscriptionBillingService`).

Signups are created with invoice-style payment collection (`payment_collection_method:
invoice`) because the demo plans do not capture a payment method at signup.

