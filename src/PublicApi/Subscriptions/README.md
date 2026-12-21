# Maxio subscription billing

Additive, parallel capability on top of the existing one-time Catalog → Basket → Order flow.
Maxio Advanced Billing is the billing system of record. Every Maxio call is made against the
contract in `maxio-spec/maxio/openapi.yaml` (paths, parameters, payloads, BasicAuth scheme,
server templates and error shapes).

## What is exposed

All routes require the PublicApi JWT bearer token (the Web storefront cookie does not work here):

| Route | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Active plans in the configured Maxio product family |
| `POST /api/subscriptions` | Subscribe the authenticated shopper to a plan (`{ "planHandle": "..." }`) |
| `GET /api/my-subscriptions` | The authenticated shopper's subscriptions, read back from Maxio |

## Configuration

Settings are bound from the `Maxio` configuration section. In development, load the supplied
environment variables into user-secrets (values never enter this repository):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Environment" "$MAXIO_ENVIRONMENT" --project src/PublicApi/PublicApi.csproj
```

* `Maxio:BaseUrl` is optional. When present it is used as the API base address verbatim;
  otherwise the base address is derived from `Maxio:Subdomain` using the production server
  template from the spec for `Maxio:Environment` (`US` → `{site}.chargify.com`,
  `EU` → `{site}.ebilling.maxio.com`).
* `Maxio:Environment` is optional and defaults to the spec's default environment (`US`).
* Missing/invalid settings produce HTTP 503 with the names of the missing keys — never a
  startup crash, so the rest of the sample API remains usable.

## Run

```bash
export DOTNET_ROLL_FORWARD=Major
export ASPNETCORE_ENVIRONMENT=Development
export UseOnlyInMemoryDatabase=true
dotnet run --no-launch-profile --project src/PublicApi/PublicApi.csproj \
  --urls "https://localhost:<APP_PORT_BLOCK_BASE+3>;http://localhost:<APP_PORT_BLOCK_BASE+4>"
```

`UseOnlyInMemoryDatabase=true` is required on machines without SQL Server LocalDB; all data
is lost on restart. The user ↔ subscription mapping does **not** depend on that database:
deterministic Maxio references derived from the JWT identity are the source of truth, so
subscriptions are still found after a restart.

## Verify the flow

```bash
API=https://localhost:<your-publicapi-https-port>

# 1. Get a bearer token from PublicApi (the seeded demo password lives in source).
TOKEN=$(curl -sk -H "Content-Type: application/json" \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  "$API/api/authenticate" | python -c "import json,sys; print(json.load(sys.stdin)['token'])")

# 2. Browse plans; pick a planHandle from the response.
curl -sk -H "Authorization: Bearer $TOKEN" "$API/api/subscription-plans"

# 3. Subscribe (first call: 201 Created, alreadySubscribed=false).
curl -sk -X POST -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"planHandle":"<handle from step 2>"}' "$API/api/subscriptions"

# 4. Double-click: repeat step 3 (200 OK, alreadySubscribed=true, same subscription id).

# 5. See it in the account (same plan, price, state and nextBillingDate).
curl -sk -H "Authorization: Bearer $TOKEN" "$API/api/my-subscriptions"
```

Without a token each route returns 401. A Maxio-side failure is mapped to 502 with the
provider's error message; a configuration problem is mapped to 503.

## Implementation notes

* `Subscriptions/Maxio/` contains the hand-written spec-bound client, models, options and
  error parsing. Reads use GET operations from the spec; retries are limited to reads, so a
  POST is never replayed.
* `SubscriptionService` derives a stable customer reference and subscription reference from
  the authenticated identity, serializes concurrent attempts for one user, and re-looks-up
  by reference if a create races another app instance. The spec guarantees one customer per
  reference. Subscribing again to a different plan returns 409.
* The Maxio customer is created only with the spec's `Customer-Attributes` fields
  (`first_name`, `last_name`, `email`, `reference`). Subscription creation uses
  `payment_collection_method: remittance` from the spec's `Collection-Method` enum, so no
  card capture / 3-DS is needed for plans that do not require a payment profile.
* `GET /api/my-subscriptions` reads `GET /customers/{customer_id}/subscriptions.json` from
  the spec; `nextBillingDate` is `current_period_ends_at` (falling back to
  `next_assessment_at`), which is the next scheduled charge.

## Tests

```bash
DOTNET_ROLL_FORWARD=Major dotnet test \
  tests/PublicApiIntegrationTests/PublicApiIntegrationTests.csproj \
  --filter "FullyQualifiedName~SubscriptionEndpoints"
```

Offline tests use a fake Maxio client and a stub `HttpMessageHandler`; they never contact
Maxio and contain no credentials.
