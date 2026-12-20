# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions are an additive capability alongside the existing cart/checkout flow.
The Maxio OpenAPI spec in `maxio-spec/maxio/openapi.yaml` (including its `components/` schemas)
is the authoritative contract for every outbound call.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans published in the configured Maxio product family |
| `POST /api/subscriptions` | `{ "planHandle": "eshop-pro" }` — subscribes the JWT caller |
| `GET /api/my-subscriptions` | The JWT caller's subscriptions, with state and next billing date |

All three require a bearer token from `POST /api/authenticate`.

### Configuration

Settings bind from the `Maxio` section with exactly these keys: `Maxio:ApiKey`,
`Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl`. No values are committed.
Load the sandbox credentials into user-secrets from the environment:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

`MAXIO_ENVIRONMENT` selects the spec's server template (US by default, EU supported).
`Maxio:BaseUrl`, when set, is used verbatim instead of the derived URL.

### Idempotency model

Maxio is the system of record. The eShopOnWeb user id is stored as the Maxio customer
`reference` (`eshopweb:user:{userId}`), and the user id plus plan handle as the
subscription `reference`. Subscribe looks up by reference before creating either entity,
and serializes concurrent attempts for the same reference. No numeric Maxio id is
hard-coded, and no local mapping table is needed (so the in-memory database constraint
does not affect correctness).

### Verify locally

```bash
DOTNET_ROLL_FORWARD=Major ASPNETCORE_ENVIRONMENT=Development \
  UseOnlyInMemoryDatabase=true \
  ASPNETCORE_URLS='https://localhost:51823;http://localhost:51824' \
  dotnet run --no-launch-profile --project src/PublicApi/PublicApi.csproj
```

Then, in another shell, authenticate and walk the flow (replace `$TOKEN` with the token
from the authenticate response):

```bash
curl -sk -X POST https://localhost:51823/api/authenticate \
  -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}'

curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:51823/api/subscription-plans
curl -sk -X POST https://localhost:51823/api/subscriptions \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"planHandle":"eshop-pro"}'
curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:51823/api/my-subscriptions
```

Repeating the subscribe call must return the same subscription id. Use `-k` only for the
local self-signed dev certificate. Functional/PublicApi integration test failures present
in this checkout are pre-existing (verified against the unmodified baseline commit).


