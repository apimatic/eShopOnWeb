# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription Billing (Maxio)

Recurring-subscription billing powered by [Maxio Advanced Billing](https://developers.chargify.com) as the billing
system of record. This is an additive, parallel capability next to the existing one-time
Catalog → Basket → Order commerce flow — nothing in the cart/checkout path depends on it.

### Endpoints (JWT-authenticated)

| Method | Route | Description |
|--------|-------|-------------|
| GET  | `/api/subscription-plans` | Lists the purchasable plans (Maxio products) of the configured product family. |
| POST | `/api/subscriptions`      | Subscribes the authenticated user to a plan. Body: `{ "productHandle": "<handle>" }` (optional — falls back to `Maxio:DefaultProductHandle`). Idempotent: a repeated subscribe returns the existing live subscription (`alreadySubscribed: true`) instead of creating a duplicate; concurrent double-clicks are deduplicated via Maxio's `uniqueness_token` duplicate prevention. |
| GET  | `/api/my-subscriptions`   | Lists all subscriptions of the authenticated user (plan, price, state, next billing date). |

Subscribe flow: the caller's username (from the JWT) is used as the Maxio customer `reference`
(stable across eShopOnWeb database restarts); the customer is looked up and created on miss
(Maxio enforces one customer per reference), the plan is resolved within the configured product
family, and the subscription is created with `payment_collection_method` from configuration
(default `invoice`, i.e. no card capture / 3-DS at subscribe time).

### Configuration (`Maxio:` section — values come from user-secrets or environment, never from the repo)

| Key | Source env var | Meaning |
|-----|----------------|---------|
| `Maxio:ApiKey`               | `MAXIO_API_KEY`               | Site API key (Basic-auth username; password is `X`). |
| `Maxio:Subdomain`            | `MAXIO_SITE_SUBDOMAIN`        | Maxio site subdomain; base address derives to `https://<subdomain>.chargify.com`. |
| `Maxio:ProductFamilyHandle`  | `MAXIO_DEFAULT_PRODUCT_FAMILY`| Product family containing the plans. |
| `Maxio:DefaultProductHandle` | —                             | Default plan when the request omits `productHandle`. |
| `Maxio:BaseUrl`              | —                             | Optional: used verbatim as the API base address instead of deriving from the subdomain. |
| `Maxio:PaymentCollectionMethod` | —                          | Optional: `automatic`, `remittance`, `invoice` (default) or `prepaid`. |

Example (local development, values read from environment — do not commit them):

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
dotnet user-secrets set --project src/PublicApi "Maxio:DefaultProductHandle" "<your-default-plan-handle>"
```

### Code map

- `src/Infrastructure/Maxio/` — options, typed Billing API client (`IMaxioBillingClient`), and the
  idempotent subscription orchestration (`MaxioSubscriptionService`). Registered by
  `Infrastructure.Dependencies.ConfigureServices` (typed `HttpClient` with Basic auth).
- `src/PublicApi/SubscriptionEndpoints/` — the three endpoints, DTOs, and caller-identity resolution.
- `SubscriptionEndpoints` tag in Swagger UI once the app is running.

