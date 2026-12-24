# Maxio recurring-subscription billing

This fork adds an additive recurring-subscription capability to eShopOnWeb. Maxio
Advanced Billing is the billing system of record; the existing
Catalog → Basket → Order checkout is unchanged.

The HTTP surface lives on **PublicApi** and is JWT-authenticated. The Maxio
interactions are implemented against the OpenAPI contract in
[`maxio-spec/maxio/openapi.yaml`](maxio-spec/maxio/openapi.yaml).

## Endpoints

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Lists the subscribable plans in the configured Maxio product family. |
| `POST` | `/api/subscriptions` | Enrolls the caller in a plan. Body: `{ "planHandle": "<handle>" }`. The body may be omitted to use the default plan. |
| `GET` | `/api/my-subscriptions` | Lists the caller's Maxio subscriptions. |

All three endpoints require a bearer token from `POST /api/authenticate`.

`POST /api/subscriptions` returns:

- **201 Created** with `created: true` when a new subscription is created.
- **200 OK** with `created: false` / `alreadySubscribed: true` when the caller
  already has a live subscription to that plan. Repeated submissions therefore
  return the same subscription instead of creating a duplicate.
- **404 Not Found** when the requested plan handle is not in the configured
  product family.

The subscription payload includes the plan handle/name, price (cents and
decimal), state, currency, current period, and `nextBillingDate`.

## Configuration

Settings bind from the `Maxio:` configuration section:

| Key | Source |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional override; when set, used verbatim as the API base address instead of `https://{Subdomain}.chargify.com` |

For local development the values are stored in the PublicApi project's
**user-secrets** (outside the repository):

```bash
dotnet user-secrets set --project src/PublicApi/PublicApi.csproj "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi/PublicApi.csproj "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi/PublicApi.csproj "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

The `MAXIO_*` environment variables are also mapped onto the same `Maxio:`
keys at startup, so a deployed instance can be configured without
user-secrets. No credential values are committed to the repository.

## Design notes

- **System of record:** the eShopOnWeb user id is stored as the Maxio customer
  `reference`. Customer and subscription lookups therefore survive application
  restarts without a local billing database.
- **Idempotency:** subscribe attempts are serialized per user; the service
  looks up the customer by reference and checks for an existing live
  subscription to the same product before creating one. A deterministic
  subscription reference (`eshop-{userId}-{planHandle}`) plus a duplicate
  lookup after a 422 covers concurrent requests across processes.
- **No card capture:** plans that require a payment method are not exposed by
  this flow. New subscriptions use Maxio `remittance` collection so Maxio
  creates the subscription and issues an invoice rather than attempting an
  immediate card charge.
- **Default plan:** when `planHandle` is omitted, the highest-priced
  subscribable plan is used. This is deterministic and does not hard-code a
  catalog-specific handle.
- **Resilience:** Maxio errors are surfaced as 502/503 responses with the
  provider's error detail; configuration problems are reported as 503.

## Verify the integration

1. Start PublicApi (in-memory database, development environment):

   ```bash
   UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major \
     dotnet run --project src/PublicApi/PublicApi.csproj --launch-profile PublicApi
   ```

2. Get a JWT for a seeded user:

   ```bash
   curl -sS -H "Content-Type: application/json" \
     -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
     https://localhost:55383/api/authenticate
   ```

   Copy the `token` value and use it as `Authorization: Bearer <token>` below.

3. Browse plans:

   ```bash
   curl -sS -H "Authorization: Bearer <token>" \
     https://localhost:55383/api/subscription-plans
   ```

4. Subscribe to the Pro plan (repeat the same request to observe the
   idempotent 200 response and unchanged subscription id):

   ```bash
   curl -sS -H "Authorization: Bearer <token>" -H "Content-Type: application/json" \
     -d '{"planHandle":"eshop-pro"}' \
     https://localhost:55383/api/subscriptions
   ```

5. Confirm it appears on the account:

   ```bash
   curl -sS -H "Authorization: Bearer <token>" \
     https://localhost:55383/api/my-subscriptions
   ```

Run the Maxio regression tests with:

```bash
DOTNET_ROLL_FORWARD=Major dotnet test tests/IntegrationTests/IntegrationTests.csproj \
  --filter "FullyQualifiedName~Subscriptions"
```
