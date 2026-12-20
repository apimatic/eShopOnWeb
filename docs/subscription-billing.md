# Maxio subscription billing (PublicApi)

An additive recurring-subscription capability alongside the existing one-time
Catalog → Basket → Order flow. Maxio Advanced Billing is the system of record;
eShopOnWeb stores only stable references, so the mapping survives restarts and
does not depend on SQL Server or the in-memory database.

## Configuration

Bind these exact keys from the `Maxio:` configuration section (no values belong
in `appsettings*.json`, launch profiles, scripts, tests, or any other repository file):

| Key | Source environment variable | Required |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | yes |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | yes |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | yes |
| `Maxio:BaseUrl` | — | no |

`Maxio:BaseUrl`, when present, is used verbatim as the API base address; otherwise
the address is derived as `https://{Maxio:Subdomain}.chargify.com`. Load the secrets
into .NET user-secrets for the PublicApi project (stored outside the repository):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

## Run

Use the assigned port block and the in-memory provider when SQL Server LocalDB is
unavailable:

```bash
UseOnlyInMemoryDatabase=true ASPNETCORE_ENVIRONMENT=Development \
  ASPNETCORE_URLS="https://localhost:52183;http://localhost:52184" \
  dotnet run --project src/PublicApi --no-launch-profile
```

`DOTNET_ROLL_FORWARD=Major` can be added if the installed SDK/runtime differs from
`global.json` (the file now allows `latestMajor` roll-forward). Trust the HTTPS dev
certificate with `dotnet dev-certs https --trust` if curl rejects the connection.

## Endpoints

All three are JWT-authenticated; the identity comes from the bearer token.

| Method | Path | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Active plans from the configured Maxio product family |
| `POST` | `/api/subscriptions` | Subscribe the caller to `{ "planHandle": "..." }` |
| `GET` | `/api/my-subscriptions` | The caller's subscriptions with plan, price, state, next billing date |

## Verify with curl

1. Get a bearer token from PublicApi (the Web storefront cookie does not work here):

   ```bash
   curl -sS -X POST https://localhost:52183/api/authenticate \
     -H 'Content-Type: application/json' \
     -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   ```

   Set `TOKEN` to the `token` field in the response.

2. List plans and note a `handle`:

   ```bash
   curl -sS -H "Authorization: Bearer $TOKEN" https://localhost:52183/api/subscription-plans
   ```

3. Subscribe (this is safe to repeat — a double-click reuses the same subscription):

   ```bash
   curl -sS -X POST https://localhost:52183/api/subscriptions \
     -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
     -d '{"planHandle":"eshop-pro"}'
   ```

   The `201` response contains `subscription.id`, `planHandle`, `priceInCents`,
   `state`, and `nextBillingDate`.

4. Confirm it appears in the account:

   ```bash
   curl -sS -H "Authorization: Bearer $TOKEN" https://localhost:52183/api/my-subscriptions
   ```

5. Negative checks: omit the bearer token (expect `401`) or post an unknown
   `planHandle` (expect `404`). Unit tests: `dotnet test tests/SubscriptionBillingTests`.

## Implementation notes

- Maxio API authentication is HTTP Basic with the API key as username and `X` as password.
- Plans are read from `GET /product_families/handle:{handle}/products.json`, so numeric
  IDs are never hard-coded. A subscribe request validates the handle against that family.
- The Maxio customer reference is `eshoponweb:user:{ApplicationUser.Id}` and the
  subscription reference appends `:subscription:{planHandle}`. Both are unique/stable,
  so lookups by reference are the primary idempotency mechanism.
- Mutating calls also carry a top-level `uniqueness_token`. Maxio returns `409` for a
  spent token and does not replay the original response, so a `409`/`422` is recovered
  by reading the resource back by reference; an in-process gate serializes concurrent
  requests for the same reference.
- Plans without a required payment method are enrolled with
  `payment_collection_method: remittance` — no card capture or 3-DS.
- Next billing date is mapped from Maxio's `current_period_ends_at` (falling back to
  `next_assessment_at`).

## Verified Maxio API sources

The wire contract was confirmed against the official developer documentation and
live sandbox calls before implementation:

- [Authentication](https://developers.maxio.com/http/getting-started/authentication)
- [Duplicate prevention](https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention)
- [List products for a product family](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/product-families/list-products-for-product-family)
- [Create customer](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/create-customer) and [read customer by reference](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/read-customer-by-reference)
- [Create subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), [find subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/find-subscription), [read subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/read-subscription), and [list subscriptions](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/list-subscriptions)
