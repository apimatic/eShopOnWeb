# Subscription billing with Maxio Advanced Billing

This is an **additive** capability in `src/PublicApi`. The existing catalog → basket → order flow is unchanged. Maxio Advanced Billing is the system of record for plans, customers, and subscriptions.

## What the API exposes

All three routes require a JWT bearer token from `POST /api/authenticate` (the Web host's cookie is not accepted).

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Plans (Maxio Products) in the configured product family, with handle, price, and billing interval |
| `POST` | `/api/subscriptions` | Body: `{ "planHandle": "..." }` — subscribes the token's user |
| `GET` | `/api/my-subscriptions` | Subscriptions belonging to the token's user |

Responses include `subscription.id`, `state`, `planHandle`, `planName`, `price` / `priceInCents`, `nextBillingDate` (Maxio `next_assessment_at`), and `paymentCollectionMethod`.

## Configuration (no secret values belong in the repo)

The PublicApi binds exactly these keys from the `Maxio:` configuration section:

- `Maxio:ApiKey` ← `MAXIO_API_KEY`
- `Maxio:Subdomain` ← `MAXIO_SITE_SUBDOMAIN`
- `Maxio:ProductFamilyHandle` ← `MAXIO_DEFAULT_PRODUCT_FAMILY`
- `Maxio:BaseUrl` — optional; when set it is used verbatim instead of deriving `https://{subdomain}.chargify.com`

The app maps the three `MAXIO_*` variables into the section at startup, and also accepts standard `Maxio__*` environment variables and .NET user-secrets. `MAXIO_ENVIRONMENT` is informational here: sandbox sites use the same `https://{subdomain}.chargify.com` host pattern; other hosts (for example EU) are selected with `Maxio:BaseUrl`. To load the variables into user-secrets on this machine:

```bash
dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

Only key **names** are committed. Never put the values in `appsettings*.json`, launch profiles, scripts, or tests.

## Maxio contract used (verified against official docs and the sandbox)

- Auth: HTTP Basic with the API key as username and `X` as password; TLS only.
- Plans: `GET /product_families/handle:{family}/products.json` (handles, never numeric ids); archived products are omitted.
- Customer: `GET /customers/lookup.json?reference=…`, else `POST /customers.json`. The reference is `eshop-user:{userId}` from the JWT's `NameIdentifier` claim.
- Subscribe: `POST /subscriptions.json` with `customer_id`, `product_handle`, a subscription `reference` of `eshop-sub:{userId}:{planHandle}`, `payment_collection_method: remittance` (falls back to the documented legacy value `invoice` if the site rejects it), and a top-level `uniqueness_token`.
- Read back: `GET /customers/{id}/subscriptions.json`.

`remittance` is required for these no-card plans: without it Maxio rejects signup with `No payment method was on file for the … balance`.

### Double-click safety

1. Customer reference is unique in Maxio; a concurrent create that loses the race re-reads the existing customer.
2. Subscription reference is deterministic per user + plan and unique in Maxio. A duplicate create (409, or "Reference must be unique" 422) re-reads the customer's subscriptions and returns the existing one.
3. Maxio `uniqueness_token` protects retries after a timeout; a 409 also triggers read-back.

No local userId ↔ subscription table is needed, so idempotency survives app restarts and the in-memory database caveat.

## Build and run on this machine

```bash
export DOTNET_ROLL_FORWARD=Major
dotnet restore eShopOnWeb.sln
dotnet build eShopOnWeb.sln --no-restore
DOTNET_ROLL_FORWARD=Major ASPNETCORE_ENVIRONMENT=Development \
  UseOnlyInMemoryDatabase=true \
  ASPNETCORE_URLS='https://localhost:52003;http://localhost:52004' \
  dotnet run --project src/PublicApi/PublicApi.csproj --no-launch-profile --no-build
```

Ports must stay inside the assigned block (`APP_PORT_BLOCK_BASE`…`+APP_PORT_BLOCK_SIZE-1`; the launch profile uses 52003/52004 here). Stop the previous instance before rebuilding to avoid locked DLLs. Use `curl -k` if the dev certificate is not trusted (`dotnet dev-certs https --check`).

## Step-by-step verification

Use a shell where the `MAXIO_*` variables are set for step 0; after that the app reads them itself.

1. **Authenticate** (PublicApi JWT, not the Web cookie):

   ```bash
   curl -k -s -X POST https://localhost:52003/api/authenticate \
     -H 'Content-Type: application/json' \
     -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   export TOKEN='<token from the JSON response>'
   ```

2. **List plans** — expect `200` and the seeded plans/handles from the configured family:

   ```bash
   curl -k -s https://localhost:52003/api/subscription-plans \
     -H "Authorization: Bearer $TOKEN"
   ```

3. **Subscribe** — pass a handle returned in step 2; expect `201` with `createdNow: true`, `state: active`, price, and `nextBillingDate`:

   ```bash
   curl -k -s -X POST https://localhost:52003/api/subscriptions \
     -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
     -d '{"planHandle":"eshop-pro"}'
   ```

4. **Double-click** — repeat step 3; expect `200`, `createdNow: false`, and the **same** subscription id.

5. **Account view** — expect exactly that subscription, with plan, state, price, and next billing date:

   ```bash
   curl -k -s https://localhost:52003/api/my-subscriptions \
     -H "Authorization: Bearer $TOKEN"
   ```

6. **Negative checks** — no token gives `401`; an unknown `planHandle` gives `400`; a different seeded user (`admin@microsoft.com`, same password) sees an empty `my-subscriptions` until they subscribe themselves.

7. **BaseUrl override** (optional) — start with `Maxio__BaseUrl` pointing at the sandbox host and an intentionally invalid `MAXIO_SITE_SUBDOMAIN`; step 2 still returns plans because the override is used verbatim.

## Tests

```bash
DOTNET_ROLL_FORWARD=Major dotnet test tests/UnitTests/UnitTests.csproj
DOTNET_ROLL_FORWARD=Major dotnet test tests/PublicApiIntegrationTests/PublicApiIntegrationTests.csproj
```

The integration tests replace `IMaxioBillingClient` with a stub, so they need no Maxio credentials or network. Five unrelated `FunctionalTests` (Web host HTTPS redirects) fail on this machine independently of this feature.
