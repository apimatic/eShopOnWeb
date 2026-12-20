# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing (additive capability)

Maxio Advanced Billing is the system of record for recurring plans. All Maxio calls are
made against the OpenAPI contract in `maxio-spec/maxio/openapi.yaml` (hand-written
`MaxioClient` in `Subscriptions/`; no generated SDK). The existing catalog/basket/order
flow is untouched.

Authenticated (JWT) endpoints:

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans and prices from the configured Maxio product family |
| `POST /api/subscriptions` | Subscribe the current shopper (optional `planHandle`; defaults to the highest-priced active plan) |
| `GET /api/my-subscriptions` | The current shopper's subscriptions, with plan, price, state and next billing date |

The JWT username is used as the Maxio customer `reference` and, suffixed with the plan
handle, as the subscription `reference`. Both are looked up before creation, so a
retry/double-click returns the existing subscription (`created: false`, HTTP 200)
instead of creating another. Subscriptions are created with the spec-defined
`payment_collection_method: remittance`, so no card capture is needed.

### Configuration

Settings live in the `Maxio` configuration section; no values are in this repository.
For development, load the supplied environment variables into user-secrets:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

`Maxio:BaseUrl` is optional; when set it is used verbatim, otherwise the base URL is
derived from the spec's server template (`https://{subdomain}.chargify.com`). The API
key is sent as HTTP Basic username with password `x`, exactly as the spec's
`BasicAuth` scheme requires.

### Run and verify locally

```bash
# Ports must stay inside APP_PORT_BLOCK_BASE..+APP_PORT_BLOCK_SIZE-1
ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true \
  ASPNETCORE_URLS='https://localhost:51983;http://localhost:51984' \
  dotnet run --project src/PublicApi/PublicApi.csproj --no-launch-profile

# 1. Get a JWT from PublicApi's authenticate endpoint (storefront cookies do not work here)
TOKEN=$(curl -sk -X POST https://localhost:51983/api/authenticate \
  -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  | python -c 'import json,sys; print(json.load(sys.stdin)["token"])')

# 2. Browse plans
curl -sk https://localhost:51983/api/subscription-plans -H "Authorization: Bearer $TOKEN"

# 3. Subscribe (retry this call: the second response has created=false and the same id)
curl -sk -X POST https://localhost:51983/api/subscriptions \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"planHandle":"eshop-pro"}'

# 4. Confirm it in the shopper's account
curl -sk https://localhost:51983/api/my-subscriptions -H "Authorization: Bearer $TOKEN"
```

The plan handle above is an example from the demo catalog; any handle returned by
step 2 works. Omit `planHandle` to use the default plan.

### Spec operations used

| Capability | Operation in the OpenAPI spec |
| --- | --- |
| List plans | `GET /product_families/{product_family_id}/products.json` |
| Plan price | `GET /products/{product_id}/price_points.json` |
| Customer lookup / create | `GET /customers/lookup.json`, `POST /customers.json` |
| Subscription lookup / create / read | `GET /subscriptions/lookup.json`, `POST /subscriptions.json`, `GET /subscriptions/{subscription_id}.json` |
| Account view | `GET /subscriptions.json?customer_id=...` |

Next billing date is mapped from `current_period_ends_at`: `Subscription.yaml` does not
have a `next_billing_at` response field.

### Tests

```bash
dotnet test tests/PublicApiIntegrationTests/PublicApiIntegrationTests.csproj \
  --filter 'FullyQualifiedName~SubscriptionEndpoints'
```

These tests use stubbed HTTP responses and a fake Maxio client; they never call the
sandbox or need credentials.
