# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

The `Subscriptions/` folder adds recurring-subscription billing backed by
[Maxio Advanced Billing](https://developers.maxio.com/) as the billing system of record.
It is an additive, parallel capability: the existing Catalog → Basket → Order one-time
commerce flow is unchanged.

### Endpoints (JWT-authenticated)

| Method | Route | Purpose |
|--------|-------|---------|
| GET | `/api/subscription-plans` | Lists the plans (products) of the configured Maxio product family |
| POST | `/api/subscriptions` | Subscribes the caller to a plan (`{"productHandle": "eshop-pro"}`); idempotent |
| GET | `/api/my-subscriptions` | Lists every subscription (any state) belonging to the caller |

The caller's identity comes from the JWT (`nameid`, `name`, `email` claims), obtained from
`POST /api/authenticate`. Each eShopOnWeb user maps to a Maxio customer keyed by the stable
reference `eshoponweb-{userId}`; Maxio enforces reference uniqueness, and subscribes are
additionally serialized per user (in-process gate) and guarded by a per-(user, plan, minute)
`uniqueness_token`, so a double-click never creates two customers or two subscriptions.

Subscriptions are created with `payment_collection_method: "remittance"` — the seeded plans do
not require a payment method, so no card capture (or 3-D Secure flow) is needed.

### Configuration

All settings live in the `Maxio:` configuration section; **values are never committed**:

| Key | Environment variable | Notes |
|-----|----------------------|-------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Advanced Billing API key (Basic auth username) |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; base URL derives to `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family whose products are the plans |
| `Maxio:BaseUrl` | `MAXIO_BASE_URL` | Optional override used verbatim instead of the derived URL |

In Development the values are also loaded from .NET user-secrets (project id is in
`PublicApi.csproj`); `MAXIO_*` environment variables are mapped onto the section at startup in
every environment (`MaxioConfigurationExtensions.AddMaxioEnvironmentOverrides`).

### Local setup

```bash
# one-time: store credentials in user-secrets (values from your environment)
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"

# run (in-memory DB, no LocalDB needed)
UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi
```

Then authenticate (`demouser@microsoft.com` / `Pass@word1` in the seeded in-memory identity
store), grab the `token` from `POST /api/authenticate`, and call the endpoints with
`Authorization: Bearer <token>` (see Swagger UI at `/swagger`).

