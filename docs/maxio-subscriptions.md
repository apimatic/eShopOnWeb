# Maxio subscription billing (PublicApi)

An additive subscription capability hosted in `src/PublicApi`. The existing one-time
Catalog → Basket → Order flow is unchanged; Maxio Advanced Billing is the system of
record for plans, customers, and subscriptions.

## Endpoints

All three endpoints are JWT-authenticated against the PublicApi host (the storefront
cookie does not work here). The eShopOnWeb user identity is taken from the bearer token,
never from the request body.

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Lists the unarchived plans in the configured Maxio product family. |
| `POST` | `/api/subscriptions` | Ensures a Maxio customer exists, subscribes them to `planHandle`, returns plan / price / state / next billing date. Idempotent. |
| `GET` | `/api/my-subscriptions` | Lists the caller's subscriptions as held in Maxio. |

Example subscribe body: `{ "planHandle": "eshop-pro" }` — plan handles come from
`GET /api/subscription-plans`; no numeric Maxio ID is used by the integration.

Status codes: `201` on subscribe (including a repeated subscribe that returns the
existing subscription), `400` for a missing handle, `401` without a valid JWT, `404`
for a plan that is not in the configured family, and `502` when Maxio cannot be reached
or rejects the request.

## Configuration

Settings are bound only from the `Maxio` configuration section:

| Key | Source | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Basic-auth API key (paired with the literal password `x`). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Used to derive `https://<subdomain>.chargify.com`. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Handle of the product family that contains the plans. |
| `Maxio:BaseUrl` | optional | When set, used verbatim as the API base address instead of deriving one. |

No credential values belong in `appsettings*.json`, launch profiles, scripts, tests, or
commits. Load the supplied environment variables into user-secrets once per machine:

```bash
dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

Startup fails fast if the required keys are missing or malformed.

## Idempotency and cardless signup

- Customer reference: `eshop-user-<SHA256(username)>`. `GET /customers/lookup.json?reference=…`
  finds an existing customer; `POST /customers.json` is only sent when it is absent.
  Maxio enforces reference uniqueness (a concurrent duplicate returns `422`), so a
  double-click cannot create two customers.
- Subscription reference: `eshop-sub-<SHA256(username|planHandle)>`. Maxio also enforces
  uniqueness here. `GET /subscriptions/lookup.json?reference=…` returns the existing
  subscription before any second `POST /subscriptions.json` is attempted.
- No userId ↔ subscription mapping is stored in eShopOnWeb databases, so the behaviour
  survives in-memory-database restarts and works across API instances.
- Subscriptions are created with `payment_collection_method: remittance`. The seeded
  plans do not require a payment method, but Maxio still tries to collect a positive
  signup balance under automatic collection and rejects a cardless subscription;
  remittance is the documented collection method for manual collection. No card data
  is captured or sent by this integration.

## Run and verify locally

`global.json` rolls forward to the installed SDK; the app needs `DOTNET_ROLL_FORWARD=Major`
at runtime. There is no LocalDB on the dev machine, so use the in-memory database.
Bind only to the assigned port block (`APP_PORT_BLOCK_BASE` … `+APP_PORT_BLOCK_SIZE-1`).

```bash
DOTNET_ROLL_FORWARD=Major dotnet build Everything.sln
cd src/PublicApi
DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true ASPNETCORE_ENVIRONMENT=Development \
  ASPNETCORE_URLS="https://localhost:$((APP_PORT_BLOCK_BASE+3));http://localhost:$((APP_PORT_BLOCK_BASE+4))" \
  dotnet bin/Debug/net8.0/PublicApi.dll
```

In another terminal (adjust the port to your assigned block):

```bash
API=https://localhost:$((APP_PORT_BLOCK_BASE+3))

# 1. No token -> 401
curl -k -o /dev/null -w '%{http_code}\n' "$API/api/subscription-plans"

# 2. Get a bearer token from PublicApi's authenticate endpoint (seeded demo user)
TOKEN=$(curl -sk -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  "$API/api/authenticate" | python -c 'import json,sys;print(json.load(sys.stdin)["token"])')

# 3. Browse plans -> expect eshop-pro and basic-plan with their prices
curl -sk -H "Authorization: Bearer $TOKEN" "$API/api/subscription-plans"

# 4. Subscribe twice -> both 201 with the SAME subscription id/state/nextBillingDate
for i in 1 2; do
  curl -sk -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
    -d '{"planHandle":"eshop-pro"}' "$API/api/subscriptions"
done

# 5. See it in the account -> one subscription with plan/price/state/nextBillingDate
curl -sk -H "Authorization: Bearer $TOKEN" "$API/api/my-subscriptions"
```

Restarting the API and repeating step 5 still returns the same subscription: the mapping
lives in Maxio's deterministic reference, not in the in-memory database.

## Automated tests

```bash
DOTNET_ROLL_FORWARD=Major dotnet test tests/UnitTests/UnitTests.csproj
DOTNET_ROLL_FORWARD=Major dotnet test tests/PublicApiIntegrationTests/PublicApiIntegrationTests.csproj \
  --filter 'FullyQualifiedName~SubscriptionEndpoints'
```

Unit tests use a fake `HttpMessageHandler` (no network, no credentials); endpoint tests
use a stub billing service. Neither test suite writes secrets to the repository.
