# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

The `SubscriptionEndpoints` folder adds recurring-subscription billing on top of the one-time
commerce flow, with [Maxio Advanced Billing](https://developers.maxio.com) as the billing system
of record. It is purely additive — the existing catalog/basket/order flow is unchanged.

| Endpoint | Auth | Description |
|---|---|---|
| `GET /api/subscription-plans` | JWT | Lists the plans (products) in the configured Maxio product family. |
| `POST /api/subscriptions` | JWT | Subscribes the caller to a plan (`{"productHandle":"eshop-pro"}` or `{"productId":7130995}`). Idempotent: returns the existing subscription (HTTP 200, `created=false`) when the caller already holds a non-ended subscription to that plan; creates one otherwise (HTTP 201). |
| `GET /api/my-subscriptions` | JWT | Lists every subscription (any state) of the caller. |

The caller's identity comes from the JWT (obtain one via `POST /api/authenticate`). The eShopOnWeb
user id is stored as the Maxio customer `reference`, so a Maxio customer is created at most once
per user, and subscription enrollment is safe to retry (a fresh `uniqueness_token` guards each
create call).

### Configuration

Settings are bound from the `Maxio:` configuration section (see
`src/Infrastructure/Maxio/MaxioOptions.cs`). No values belong in the repository — supply them
via user-secrets (Development) or environment variables:

| Key | Source env var | Purpose |
|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio site API key (HTTP Basic username). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; base URL derives as `https://{subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family containing the subscription plans. |
| `Maxio:BaseUrl` | — | Optional override used verbatim instead of deriving from the subdomain. |

Example (user-secrets for this project):

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

Subscriptions are created with the `remittance` collection method, which allows enrollment
without a payment profile on file (matches plans configured with no payment method required —
no card capture / 3-D Secure in this flow).

