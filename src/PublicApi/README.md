# PublicApi

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive, JWT-authenticated subscription capability. Maxio is the billing system of
record; the existing one-time Catalog → Basket → Order flow is untouched.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans in the configured Maxio product family (handle, name, price in cents, interval) |
| `POST /api/subscriptions` with `{"productHandle":"<handle>"}` | Ensure a Maxio customer exists, enroll the caller in the plan, return plan/price/state/next billing date |
| `GET /api/my-subscriptions` | The caller's subscriptions from that product family |

**Identity and idempotency.** The bearer token's user is resolved to the eShopOnWeb user
ID, and that ID is hashed into a stable Maxio customer `reference`. Each user/plan pair
also gets a deterministic subscription `reference` and `uniqueness_token`. A repeat or
double-click looks up the existing subscription in Maxio and returns it (HTTP 200) instead
of enrolling again; no local userId ↔ subscription persistence is needed. With the real
SQL-backed identity store this identity is stable across restarts. With
`UseOnlyInMemoryDatabase=true` the seeded user IDs change on every restart, so a new run
creates a new Maxio customer reference — the documented in-memory caveat. Enrollment uses
Maxio's documented cardless `remittance` collection method — no card data is collected.
Plans that require a payment method are rejected with HTTP 422.

### Configuration

All Maxio values are bound from the `Maxio` configuration section; none are hard-coded:

| Key | Source (this workspace) |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | optional verbatim override; otherwise derived as `https://{subdomain}.chargify.com` |

`MAXIO_ENVIRONMENT=EU` selects the documented EU host when no `Maxio:BaseUrl` override is
present. The app reads the `MAXIO_*` variables directly; for local development without
them in the process environment, load them once into user-secrets (values stay outside
the repository):

```bash
dotnet user-secrets set Maxio:ApiKey "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set Maxio:Subdomain "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set Maxio:ProductFamilyHandle "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

### Run and verify

This machine has only the .NET 10 SDK and no SQL Server LocalDB, so:

```bash
export DOTNET_ROLL_FORWARD=Major
export UseOnlyInMemoryDatabase=true
export ASPNETCORE_ENVIRONMENT=Development
export ASPNETCORE_URLS='https://localhost:52025;http://localhost:52024'
dotnet run --no-build --project src/PublicApi/PublicApi.csproj
```

Use only your assigned port block. With the API running (use `-k` only with the trusted
local dev certificate):

```bash
# 1. Get a JWT from PublicApi (the storefront cookie does not work here)
TOKEN=$(curl -sk -X POST https://localhost:52025/api/authenticate \
  -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  | python -c 'import json,sys; print(json.load(sys.stdin)["token"])')

# 2. Browse plans; pick a handle from this response
curl -sk https://localhost:52025/api/subscription-plans -H "Authorization: Bearer $TOKEN"

# 3. Subscribe (first call: 201 Created; repeat/double-click: 200 OK, same id)
curl -sk -X POST https://localhost:52025/api/subscriptions \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"productHandle":"<handle-from-step-2>"}'

# 4. Confirm the enrollment in the account view
curl -sk https://localhost:52025/api/my-subscriptions -H "Authorization: Bearer $TOKEN"
```

Expected: no token → 401; unknown handle → 404; plan requiring a payment method → 422.
The subscribe response reports the Maxio subscription id, plan handle/name, price in
cents, state (`active`), `nextBillingAt`, and collection method; the values are read back
from Maxio after creation.

Tests (subscription endpoint tests use an in-memory Maxio stand-in, so no credentials are
needed):

```bash
DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true \
  dotnet test tests/PublicApiIntegrationTests/PublicApiIntegrationTests.csproj \
  --filter FullyQualifiedName~SubscriptionEndpointsTest
```
