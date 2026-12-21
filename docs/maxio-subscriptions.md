# Maxio subscription billing (PublicApi)

An additive, parallel capability to the existing one-time Catalog → Basket → Order flow.
Maxio Advanced Billing is the billing system of record. The authoritative contract for every
Maxio call is `maxio-spec/maxio/openapi.yaml` (including its referenced component files);
the client in `src/Infrastructure/Billing/Maxio` is hand-written against those operations,
parameters, schemas, error models, basic-auth scheme and server URL templates.

## Endpoints (JWT required on all three)

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Active plans in the configured product family, with Maxio price data. |
| `POST` | `/api/subscriptions` | Subscribe the token's user to `{ "planHandle": "..." }` (omit the body field to use the catalog's flagship/highest-priced plan — Pro in the seeded sandbox). |
| `GET` | `/api/my-subscriptions` | Subscriptions owned by the token's user. |

`POST /api/subscriptions` returns the Maxio subscription id, state, plan handle/name, price,
price point, interval and next billing date (`current_period_ends_at` from the spec, falling
back to `next_assessment_at`). `created: true` means this call created it; `false` means an
existing subscription was returned.

## Configuration

| Config key | Source | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Stored in .NET user-secrets; used as HTTP Basic username, password `x` (spec security scheme). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain for the spec server template. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Handle used to filter `/products.json`; no numeric catalog ids in code. |
| `Maxio:BaseUrl` | optional | Verbatim base-URL override. `MAXIO_BASE_URL` also maps to it. |
| — | `MAXIO_ENVIRONMENT` | `US` → `https://{site}.chargify.com`, `EU` → `https://{site}.ebilling.maxio.com`. |

Values are never written into `appsettings*.json`, launch profiles or scripts. To provision
user-secrets in this clone (values come from the process environment, not from a file):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

`Program.cs` also maps the `MAXIO_*` variables into the `Maxio:` section at runtime, so the
API works in environments where user-secrets are not loaded.

## Running locally (this machine)

```bash
export DOTNET_ROLL_FORWARD=Major
export UseOnlyInMemoryDatabase=true
dotnet run --project src/PublicApi/PublicApi.csproj --launch-profile PublicApi
```

The in-memory provider resets seeded users on restart, so obtain a new token after each
restart. The Maxio customer/subscription mapping does **not** depend on local storage: it is
stored in Maxio's `reference` fields, so it survives restarts.

## Verify with curl

```bash
API=https://localhost:52363

# 1. Token from PublicApi's authenticate endpoint (storefront cookies do not work here).
TOKEN=$(curl -sk -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  "$API/api/authenticate" | python -c 'import json,sys; print(json.load(sys.stdin)["token"])')

# 2. Browse plans.
curl -sk -H "Authorization: Bearer $TOKEN" "$API/api/subscription-plans"

# 3. Subscribe (Pro Plan is the sandbox default target).
curl -sk -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"planHandle":"eshop-pro"}' "$API/api/subscriptions"

# 4. Repeat step 3: the same subscription id is returned with "created": false.

# 5. See it in the account.
curl -sk -H "Authorization: Bearer $TOKEN" "$API/api/my-subscriptions"
```

## Idempotency and payment notes

- Customer reference is `eshop:{Identity user id from the JWT}`; subscription reference is
  `eshop:{user id}:{plan handle}`. Maxio enforces a unique customer reference; lookups precede
  every create, and a conflict response triggers a re-lookup. A per-process gate collapses
  concurrent double-clicks in one instance.
- Tokens now include `ClaimTypes.NameIdentifier` (the Identity user id), so a renamed user
  name cannot orphan a subscription. Tokens without it fall back to the user name.
- `GET /site.json` (`relationship_invoicing_enabled`, a spec field) selects a spec-valid
  `payment_collection_method`: `remittance` for Relationship Invoicing sites, otherwise
  `invoice`. This is what allows the seeded no-card plans to subscribe without card capture.
- Plans are filtered to non-archived products whose family handle matches configuration and
  that do not require a credit card. Product and price-point data comes from `/products.json`
  and `/products/{product_id}/price_points.json` (handle form: `handle:my-plan`); cached for
  five minutes.

## Tests

```bash
DOTNET_ROLL_FORWARD=Major dotnet test tests/UnitTests/UnitTests.csproj --filter FullyQualifiedName~Billing
```

The unit tests cover base-URL derivation, reference determinism, spec-shaped error messages
and subscribe idempotency with a fake Maxio client. The full solution's pre-existing
FunctionalTests / PublicApiIntegrationTests failures on this machine are unrelated to this
feature (verified against the unmodified baseline).
