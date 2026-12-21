# Maxio subscription billing (PublicApi)

An additive, JWT-authenticated subscription capability. The existing catalog → basket →
order flow is unchanged; Maxio Advanced Billing remains the system of record for plans,
customers and subscriptions.

## Endpoints

| Method | Route | Behaviour |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Lists non-archived plans in the configured Maxio product family. |
| `POST` | `/api/subscriptions` | Ensures a Maxio customer for the token user, enrolls them in a plan, and returns plan, price, state and next billing date. Idempotent. |
| `GET` | `/api/my-subscriptions` | Lists the token user's subscriptions as recorded in Maxio. |

All three require `Authorization: Bearer <jwt>` from `POST /api/authenticate`. The user is
taken from the token's `ClaimTypes.Name`; no user or customer identifier is accepted from
the request body.

`POST /api/subscriptions` accepts `{"planHandle":"<plan handle>"}`, the alias
`productHandle`, or `planId`. With no selector, the highest-priced active plan in the
configured family is used, so no plan handle is hard-coded in the build.

## Maxio API contract used

Verified against Maxio's official developer portal/SDK and exercised against the sandbox:

- `GET /product_families/handle:{handle}/products.json` — plans (wrapped as `{"product": ...}`).
- `GET /customers/lookup.json?reference=...` — 404 when absent.
- `POST /customers.json` — `first_name`, `last_name`, `email`, `reference`.
- `GET /subscriptions/lookup.json?reference=...` — 404 when absent.
- `POST /subscriptions.json` — `customer_id`, `product_handle`, `reference`,
  `payment_collection_method`.
- `GET /subscriptions/{id}.json` — the only endpoint that returns
  `current_billing_amount_in_cents`.
- `GET /subscriptions.json?customer_id=...` and
  `GET /customers/{id}/subscriptions.json` — subscription lists.

Authentication is HTTP Basic with the API key as user name and `x` as password. The API
host is `https://{subdomain}.chargify.com` unless `Maxio:BaseUrl` is supplied. No Maxio
SDK package is required; the integration uses one typed `HttpClient`.

The seeded plans do not require a payment profile. Subscriptions are created with
`payment_collection_method: remittance` (invoice billing) so no card capture or 3-D Secure
redirect is needed. A plan that requires a payment method cannot be subscribed to through
this flow; Maxio returns a validation error and the API surfaces it as HTTP 400.

## Idempotency

Customer reference: `eshop:<normalized token user name>`.
Subscription reference: `eshop:<normalized token user name>:subscription:<plan handle>`.

Both lookups happen before creation. Maxio rejects duplicate customer/subscription
references with HTTP 422, which is confirmed by the sandbox; on a concurrent double-click
the losing request re-reads the winning record by reference and returns it. No local
userId ↔ subscription table is required, so the in-memory database caveat does not affect
this capability.

## Configuration

Values come only from the `Maxio` configuration section; no value is present in this repo.

| Configuration key | Source environment variable |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | optional override; used verbatim when set |

`MAXIO_ENVIRONMENT` selects the sandbox account operationally; the API address is derived
from the subdomain (or overridden by `Maxio:BaseUrl`). To place credentials into .NET
user-secrets without writing them into the repository:

```bash
dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
# Optional: dotnet user-secrets set 'Maxio:BaseUrl' '<verbatim API base URL>' --project src/PublicApi
```

## Verify locally

1. Build and run the automated tests (the subscription tests use an in-memory Maxio stub,
   so they do not create sandbox data):

   ```bash
   DOTNET_ROLL_FORWARD=Major dotnet build src/PublicApi/PublicApi.csproj
   DOTNET_ROLL_FORWARD=Major dotnet test tests/PublicApiIntegrationTests/PublicApiIntegrationTests.csproj
   ```

2. Start the API on your assigned port block with the in-memory database:

   ```bash
   DOTNET_ROLL_FORWARD=Major ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true \
     dotnet run --project src/PublicApi --no-launch-profile --urls 'https://localhost:<port>;http://localhost:<port+1>'
   ```

3. Get a bearer token from `POST /api/authenticate` using a seeded PublicApi user
   (`demouser@microsoft.com` / `admin@microsoft.com` with the password in
   `AuthorizationConstants.DEFAULT_PASSWORD`):

   ```bash
   curl -sk -H 'Content-Type: application/json' \
     -d '{"username":"demouser@microsoft.com","password":"<seeded password>"}' \
     https://localhost:<port>/api/authenticate
   ```

4. Browse plans, subscribe twice, then check the account (replace the plan handle with one
   from the plan list):

   ```bash
   curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:<port>/api/subscription-plans
   curl -sk -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
     -d '{"planHandle":"<plan handle>"}' https://localhost:<port>/api/subscriptions
   curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:<port>/api/my-subscriptions
   ```

   Both `POST`s return the same subscription id; `my-subscriptions` shows the plan, price,
   state and next billing date read back from Maxio.

5. Stop the API before starting another instance. Sandbox cleanup (test site only) can be
   done with Maxio's purge endpoint for the subscription id returned above.
