# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive, JWT-authenticated subscription capability. Maxio is the system of record;
`maxio-spec/maxio/openapi.yaml` is the authoritative contract for every Maxio call
(paths, BasicAuth scheme with the API key as username and `x` as password, server
template, payloads and error shapes).

Endpoints:

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Plans (products) in the configured product family, with resolved price-point price, currency and interval. |
| `POST` | `/api/subscriptions` | Body `{ "planHandle": "..." }`. Ensures a Maxio customer for the JWT identity, subscribes them, and returns plan/price/state/next billing date. |
| `GET` | `/api/my-subscriptions` | Active subscriptions for the JWT identity. |

The eShopOnWeb user is correlated to Maxio via the customer `reference`
(`eshop:<email>`), which Maxio guarantees to be unique. Subscription creation is
guarded by a future `next_billing_at` (one billing interval out) so no card capture
or 3-DS is required, plus a per-user lock and subscription-reference lookup so a
double-click returns the existing subscription instead of creating a second one.
The spec defines no atomic idempotency key, so two independent app instances racing
on a *first* subscription for the same user/plan cannot be fully serialized; the
deterministic subscription reference and lookup bound that race. The Maxio response
field `current_period_ends_at` is surfaced as the next billing date.

### Configuration

Values come from the `Maxio` configuration section; keep them in .NET user-secrets,
never in `appsettings*.json` or any file in this repository:

```bash
dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
# Optional: when set, used verbatim instead of the spec's https://{site}.chargify.com template.
# dotnet user-secrets set 'Maxio:BaseUrl' 'https://my-maxio-host.example' --project src/PublicApi/PublicApi.csproj
```

`MAXIO_ENVIRONMENT` selects the sandbox site in the credential environment; the
API address itself comes from `Maxio:Subdomain`/`Maxio:BaseUrl`.

### Run and verify locally

```bash
export DOTNET_ROLL_FORWARD=Major
UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi/PublicApi.csproj --launch-profile PublicApi
# Bearer token from the existing authenticate endpoint:
curl -k -X POST https://localhost:52083/api/authenticate \
  -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
curl -k -H "Authorization: Bearer <token>" https://localhost:52083/api/subscription-plans
curl -k -X POST https://localhost:52083/api/subscriptions \
  -H "Authorization: Bearer <token>" -H 'Content-Type: application/json' \
  -d '{"planHandle":"<handle-from-plans>"}'
curl -k -H "Authorization: Bearer <token>" https://localhost:52083/api/my-subscriptions
```

The GET endpoints return `401` without a bearer token. An unknown plan returns `404`,
a missing `planHandle` returns `400`, and Maxio failures are reported as `502` with
the provider's validation message.
