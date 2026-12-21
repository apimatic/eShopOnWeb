# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive subscription capability sits alongside the one-time catalog/basket/order flow.
Maxio is the billing system of record: plans are read from its product catalog, customers are
matched by a stable `reference` derived from the eShopOnWeb user name, and subscriptions are
created with a Maxio `uniqueness_token` plus a deterministic subscription `reference`. Repeated
subscribes return the existing subscription instead of creating duplicates — including after an
in-memory database restart.

JWT-authenticated endpoints (bearer token from `POST /api/authenticate`):

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/api/subscription-plans` | Active plans in the configured Maxio product family (cached 5 minutes). |
| POST | `/api/subscriptions` | Subscribe to a plan. Body: `{"planHandle":"eshop-pro"}` (optional; defaults to the highest-priced active plan). `201` on create, `200` on idempotent replay; `created` in the response tells which happened. |
| GET | `/api/my-subscriptions` | The JWT user's subscriptions, with plan, price, state and next billing date. |

`Maxio` API errors are mapped to `400/404/409/422` (upstream) or `502` (other upstream failures);
missing configuration fails startup. No credentials appear in settings files or logs.

### Configuration

Settings are bound from the `Maxio:` section only, using these keys:

- `Maxio:ApiKey` — from `MAXIO_API_KEY`.
- `Maxio:Subdomain` — from `MAXIO_SITE_SUBDOMAIN`; derives `https://{subdomain}.chargify.com` when no override is set.
- `Maxio:ProductFamilyHandle` — from `MAXIO_DEFAULT_PRODUCT_FAMILY`.
- `Maxio:BaseUrl` — optional; when set, used verbatim as the API base address (e.g. EU hosting or a gateway).

The three environment variables above are mapped into that section at startup; the values can
also be supplied through .NET user-secrets, which is how the sandbox credentials are stored:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

`MAXIO_ENVIRONMENT` selects the sandbox region out-of-band; use `Maxio:BaseUrl` for a non-default
region instead of changing code.

### Local verification

On a machine without the ASP.NET Core 8 runtime or LocalDB (roll forward and use the in-memory
provider; keep ports inside the assigned block):

```bash
export DOTNET_ROLL_FORWARD=Major
dotnet build src/PublicApi/PublicApi.csproj
dotnet dev-certs https --check

UseOnlyInMemoryDatabase=true ASPNETCORE_ENVIRONMENT=Development \
  ASPNETCORE_URLS="https://localhost:52483;http://localhost:52484" \
  dotnet run --project src/PublicApi/PublicApi.csproj --no-build --no-launch-profile
```

In another terminal (replace `BASE` with the HTTPS port above):

```bash
BASE=https://localhost:52483
# Seeded demo account; password is AuthorizationConstants.DEFAULT_PASSWORD in this repo.
TOKEN=$(curl -sk -X POST "$BASE/api/authenticate" -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"<seeded demo password>"}' \
  | node -e 'process.stdin.on("data",d=>console.log(JSON.parse(d).token))')

curl -sk "$BASE/api/subscription-plans" -H "Authorization: Bearer $TOKEN"
curl -sk -X POST "$BASE/api/subscriptions" -H "Authorization: Bearer $TOKEN" \
  -H 'Content-Type: application/json' -d '{"planHandle":"eshop-pro"}'
curl -sk -X POST "$BASE/api/subscriptions" -H "Authorization: Bearer $TOKEN" \
  -H 'Content-Type: application/json' -d '{"planHandle":"eshop-pro"}'   # 200, created:false
curl -sk "$BASE/api/my-subscriptions" -H "Authorization: Bearer $TOKEN"
```

Stop and restart the host and repeat the second `POST`: it still returns the same subscription
(`created:false`). Omitting `planHandle` selects the highest-priced active plan; an unknown
handle returns `404`.
