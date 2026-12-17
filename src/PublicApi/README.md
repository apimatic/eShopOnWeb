# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

Maxio Advanced Billing is the billing system of record for recurring subscriptions. The capability is additive to the existing cart/checkout flow and is exposed on `PublicApi` under JWT authentication.

### Configuration

Settings are bound from the `Maxio` configuration section using these keys:

- `Maxio:ApiKey` - Maxio Advanced Billing API key (loaded from `MAXIO_API_KEY`).
- `Maxio:Subdomain` - Maxio site subdomain (loaded from `MAXIO_SITE_SUBDOMAIN`).
- `Maxio:ProductFamilyHandle` - product family containing the subscription plans (loaded from `MAXIO_DEFAULT_PRODUCT_FAMILY`).
- `Maxio:BaseUrl` - optional absolute API base URL override. When set it is used verbatim; otherwise the base URL is derived as `https://{Maxio:Subdomain}.chargify.com/`.

Do not commit credential values. Load the environment variables into .NET user-secrets for `PublicApi`:

```powershell
dotnet user-secrets --project src/PublicApi set Maxio:ApiKey "$env:MAXIO_API_KEY"
dotnet user-secrets --project src/PublicApi set Maxio:Subdomain "$env:MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets --project src/PublicApi set Maxio:ProductFamilyHandle "$env:MAXIO_DEFAULT_PRODUCT_FAMILY"
```

`MAXIO_ENVIRONMENT` is `US` for the sandbox; for an EU site or a proxy, set `Maxio:BaseUrl`.

### Endpoints

All three endpoints require a JWT bearer token from `POST /api/authenticate`.

- `GET /api/subscription-plans` - returns active plans in the configured Maxio product family.
- `POST /api/subscriptions` - subscribes the authenticated shopper to a plan. Body: `{ "planHandle": "eshop-pro" }`. Returns `201 Created` when a subscription is created and `200 OK` when an existing active subscription is returned idempotently.
- `GET /api/my-subscriptions` - returns the authenticated shopper's Maxio subscriptions, or an empty list if they have never subscribed.

### Idempotency and identity

The eShopOnWeb user identity comes from the JWT name claim and is mapped to a deterministic Maxio customer reference. Customer and subscription references are unique in Maxio, so concurrent or repeated subscribe requests converge on one customer and one active subscription per user/plan. Subscription creation uses `payment_collection_method: "remittance"`, which allows the seeded plans to be enrolled without collecting a card or triggering 3-DS.
