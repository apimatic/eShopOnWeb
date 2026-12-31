# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscriptions

Recurring plans are sold through [Maxio Advanced Billing](https://www.maxio.com), next to the one-time catalog/basket/order flow. All endpoints require a bearer token from `POST /api/authenticate`.

| Endpoint | Purpose |
|---|---|
| `GET /api/subscription-plans` | The plans on offer: the products in the configured Maxio product family. |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribes the user. `201` if a subscription was created, `200` with `alreadySubscribed: true` if the user already had the plan. |
| `GET /api/my-subscriptions` | The user's subscriptions, current ones first. |

Errors: `400` no plan given, `404` unknown plan, `422` plan requires a payment method or Maxio declined, `503` Maxio is unavailable or not configured (see the log).

### Configuration

| Key | Meaning |
|---|---|
| `Maxio:ApiKey` | API key of the Maxio site. Secret. |
| `Maxio:Subdomain` | Subdomain of the Maxio site. |
| `Maxio:ProductFamilyHandle` | Handle of the product family whose products are the plans. |
| `Maxio:BaseUrl` | Optional. Used as the API base address instead of `https://{Subdomain}.chargify.com`, for example for sites hosted in the EU (`https://{Subdomain}.ebilling.maxio.com`). |

Never put the values in this repository. In development, use user-secrets (from this folder):

```
dotnet user-secrets set "Maxio:ApiKey" "<api key>"
dotnet user-secrets set "Maxio:Subdomain" "<subdomain>"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<product family handle>"
```

Elsewhere, use environment variables (`Maxio__ApiKey` etc.) or another configuration provider.

### How it works

- **Maxio is the system of record.** Nothing is stored locally; customers are found by a reference derived from the user name.
- **Subscribing is idempotent.** A user has at most one ongoing subscription per plan. Each customer and subscription is created with a deterministic, unique `reference`, so Maxio itself rejects duplicates, also when competing requests hit different instances. See `SubscriptionService`.
- **Customers are invoiced.** No payment method is collected, so subscriptions use Maxio's `remittance` collection method, and plans that require a payment method are listed but cannot be subscribed to.
