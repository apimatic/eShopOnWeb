# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio)

The `SubscriptionEndpoints` folder adds recurring-subscription billing on top of the
one-time commerce flow, with Maxio (Billing API) as the billing system of record:

- `GET /api/subscription-plans` — lists the subscription plans (products) in the configured product family.
- `POST /api/subscriptions` — subscribes the authenticated shopper to a plan (`{ "productHandle": "..." }`).
  Idempotent: subscribing twice returns the existing subscription instead of creating duplicates.
- `GET /api/my-subscriptions` — lists the authenticated shopper's subscriptions, including state and next billing date.

All three endpoints require a JWT (see `POST /api/authenticate`). The shopper is resolved
from the token; their user id is used as the Maxio customer reference, so one eShopOnWeb
user always maps to exactly one Maxio customer.

### Configuration

Settings bind from the `Maxio` configuration section — no values belong in the repository:

| Key | Purpose | Environment fallback |
|-----|---------|----------------------|
| `Maxio:ApiKey` | Maxio site API key (HTTP Basic auth username) | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | Maxio site subdomain; API base URL is `https://{subdomain}.chargify.com` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | Product family that contains the subscription plans | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional: used verbatim as the API base address instead of deriving one from the subdomain | — |

For local development, populate user-secrets (outside the repo):

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

