# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio)

The `SubscriptionEndpoints` folder exposes recurring-subscription billing backed by
[Maxio Advanced Billing](https://docs.maxio.com/) as the billing system of record. It is
additive to the existing one-time commerce flow (catalog/basket/order):

- `GET /api/subscription-plans` - lists the subscription plans (Maxio products) of the
  configured product family.
- `POST /api/subscriptions` - subscribes the authenticated user to a plan (`productHandle`).
  Ensures a Maxio customer exists for the user and is idempotent: an existing enrollment is
  returned (`alreadySubscribed: true`, HTTP 200) instead of creating a second subscription.
- `GET /api/my-subscriptions` - lists the subscriptions held by the authenticated user.

All three endpoints require a JWT bearer token (see `POST /api/authenticate`).

### Configuration

The integration reads everything from the `Maxio` configuration section - no credential or
catalog value is hard-coded. In development these are stored in
[.NET user-secrets](https://learn.microsoft.com/aspnet/core/security/app-secrets) for this
project (never in `appsettings*.json`); outside development, supply the same keys as
environment variables (e.g. `Maxio__ApiKey`).

| Key | Purpose |
|-----|---------|
| `Maxio:ApiKey` | Maxio API key (HTTP Basic username) |
| `Maxio:Subdomain` | Maxio site subdomain; the base URL is derived as `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional override used verbatim instead of deriving a base URL from the subdomain |

