# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio)

The `SubscriptionEndpoints` folder adds recurring-subscription billing on top of the existing
one-time commerce flow, with [Maxio Advanced Billing](https://developers.chargify.com) as the
billing system of record. A logged-in shopper lists the available plans, subscribes to one, and
sees it reflected in their account. Maxio is the source of truth for customers and
subscriptions; eShopOnWeb maps its authenticated user to a Maxio customer via a stable
`reference`.

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/subscription-plans` | Lists the subscribable plans (products) in the configured Maxio product family, with price, billing interval and currency. |
| POST | `/api/subscriptions` | Subscribes the authenticated user to the plan named by `planHandle`. Ensures a Maxio customer exists for the user first. Idempotent — repeating the call returns the existing open subscription instead of creating a duplicate. |
| GET | `/api/my-subscriptions` | Lists all subscriptions belonging to the authenticated user, most recent first. |

All three endpoints require a JWT bearer token (obtain one from `POST /api/authenticate`).

### Idempotency

Double-clicking *Subscribe* can never create two Maxio customers or subscriptions:

- Customers are keyed by a stable `reference` (`eshop-<userName>`); an existing customer is
  looked up before creating, and a creation that loses a race is reconciled by looking the
  customer up again.
- Before creating a subscription, the customer's existing subscriptions are checked for an open
  one on the same plan; creation also carries a Maxio `uniqueness_token` (60-minute duplicate
  prevention window), and a 409 duplicate response is reconciled by reading the subscriptions
  back.
- Concurrent requests for the same customer are serialised in-process.

Subscriptions are created with the `remittance` payment-collection method (invoice-based), so
sign-up works without card capture — the demo plans are configured with no payment method
required.

### Configuration

Values are bound from the `Maxio:` configuration section — nothing is hard-coded:

| Key | Environment variable | Purpose |
|-----|----------------------|---------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio API key (Basic-auth username). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; the API base address is derived as `https://{subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Handle of the product family containing the plans. |
| `Maxio:BaseUrl` | — | Optional override for the API base address, used verbatim when set. |

In development the values live in [.NET user-secrets](https://learn.microsoft.com/aspnet/core/security/app-secrets)
(never in the repository); `MAXIO_*` environment variables are used as a fallback for keys that
are not otherwise configured. The API key is only ever sent in the Authorization header and is
never logged.

