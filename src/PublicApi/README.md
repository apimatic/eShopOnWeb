# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions are an additive capability alongside the existing catalog/basket/order
flow. All endpoints require a JWT bearer token from `POST /api/authenticate`:

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/api/subscription-plans` | Plans available in the configured Maxio product family |
| POST | `/api/subscriptions` | Subscribe the token's user: `{ "planHandle": "..." }` |
| GET | `/api/my-subscriptions` | Subscriptions belonging to the token's user |

Maxio is the system of record. The eShopOnWeb user id is encoded in the Maxio customer
`reference` (`eshop:{userId}`) and in each subscription `reference`
(`eshop:{userId}:{planHandle}`), so repeated subscribe requests return the existing
subscription instead of creating duplicates. Maxio's `uniqueness_token` protects the
first-time create race.

### Configuration

Settings are bound from the `Maxio` section; no values are stored in the repository:

- `Maxio:ApiKey` — from `MAXIO_API_KEY`
- `Maxio:Subdomain` — from `MAXIO_SITE_SUBDOMAIN`
- `Maxio:ProductFamilyHandle` — from `MAXIO_DEFAULT_PRODUCT_FAMILY`
- `Maxio:BaseUrl` — optional; when set, used verbatim instead of deriving the URL from
  the subdomain (`MAXIO_ENVIRONMENT=EU` selects the EU domain; anything else selects US).

Load them into user-secrets from the environment before running the API:

```bash
dotnet user-secrets set Maxio:ApiKey "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set Maxio:Subdomain "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set Maxio:ProductFamilyHandle "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

When Maxio settings are absent, only the subscription endpoints fail (503); the rest of
the API continues to work.
