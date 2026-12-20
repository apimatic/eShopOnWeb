# Maxio subscription billing (PublicApi)

An additive capability on `src/PublicApi`: a logged-in shopper browses plans, subscribes to
one, and sees it in their account. The existing Catalog → Basket → Order flow is unchanged.
**Maxio Advanced Billing is the system of record**; eShopOnWeb stores no user-to-subscription
table. The JWT "name" claim is mapped to a deterministic Maxio customer `reference`
(`eshopweb:<username>`), so the mapping survives an in-memory database restart.

## Endpoints

All three require a JWT bearer token from `POST /api/authenticate` and are tagged
`SubscriptionBilling` in Swagger.

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Active products in the configured Maxio product family. Prices come from Maxio `price_in_cents / 100`. |
| `POST` | `/api/subscriptions` | Body `{"PlanHandle":"<plan handle>"}`. Ensures the Maxio customer exists, enrolls the user, returns plan/price/state/next billing date. |
| `GET` | `/api/my-subscriptions` | Subscriptions Maxio holds for the caller (empty list if none). |

A repeated `POST` for the same user and plan returns the **same** live subscription with
`"alreadySubscribed": true` instead of creating another one. Within a process a per-user gate
serializes requests; across instances a read-before-write plus duplicate-recovery re-read
keeps the operation idempotent. Subscription creation sends no card data because the seeded
plans do not require a payment method (`payment_collection_method: "remittance"`).

Handles are stable; numeric Maxio ids are **not** (they change on re-seed). The API uses
`GET /product_families/handle:{handle}/products.json`, `GET /customers/lookup.json?reference=…`,
`POST /customers.json`, `GET /customers/{id}/subscriptions.json` and `POST /subscriptions.json`
from Maxio's official OpenAPI 3.1 export.

## Configuration

Bind from the `Maxio` section using exactly these keys; no values are checked in:

| Key | Source | Required |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | yes |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | yes |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | yes |
| `Maxio:BaseUrl` | optional override | no |

When `Maxio:BaseUrl` is set it is used verbatim as the API root. Otherwise the root is derived
from the subdomain: `https://{subdomain}.chargify.com` (US, default) or
`https://{subdomain}.ebilling.maxio.com` when `MAXIO_ENVIRONMENT` is `EU`. Both hosts are the
ones documented in Maxio's OpenAPI `servers` block.

Load the credentials into .NET user-secrets (from the environment, so nothing is written into
this repository):

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
# verify names only (values remain in the user-secrets store outside the repo)
dotnet user-secrets list | sed -E 's/=.*/=<redacted>/'
```

## Verify locally, step by step

These commands use the assigned port block and the in-memory database (no LocalDB needed).

1. Build and run the API (stop any earlier instance first):

   ```bash
   cd <repo-root>
   DOTNET_ROLL_FORWARD=Major ASPNETCORE_ENVIRONMENT=Development \
     UseOnlyInMemoryDatabase=true \
     ASPNETCORE_URLS="https://localhost:51763;http://localhost:51764" \
     dotnet run --project src/PublicApi/PublicApi.csproj --no-launch-profile
   ```

   `global.json` now uses `rollForward: latestMajor` so the installed .NET 10 SDK can build the
   net8.0 projects. If you see an HTTPS error, trust the dev cert with
   `dotnet dev-certs https --trust`.

2. Get a bearer token from PublicApi (the storefront cookie does **not** work here). The
   seeded demo credentials are in `AuthorizationConstants.DEFAULT_PASSWORD`:

   ```bash
   BASE=https://localhost:51763
   AUTH=$(curl -sk -H 'Content-Type: application/json' \
     -d '{"Username":"demouser@microsoft.com","Password":"Pass@word1"}' \
     "$BASE/api/authenticate")
   TOKEN=$(printf '%s' "$AUTH" | python -c "import sys,json; print(json.load(sys.stdin)['token'])")
   ```

3. List plans and confirm the seeded handles are present (`eshop-pro`, `basic-plan`):

   ```bash
   curl -sk -H "Authorization: Bearer $TOKEN" "$BASE/api/subscription-plans" | python -m json.tool
   ```

4. Subscribe to the default target and confirm `state`, `price`, and `nextBillingDate`:

   ```bash
   curl -sk -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
     -d '{"PlanHandle":"eshop-pro"}' "$BASE/api/subscriptions" | python -m json.tool
   ```

5. Repeat step 4. The second response has the **same** subscription `id` and
   `"alreadySubscribed": true` — no duplicate was created.

6. Confirm the account view:

   ```bash
   curl -sk -H "Authorization: Bearer $TOKEN" "$BASE/api/my-subscriptions" | python -m json.tool
   ```

7. Optional checks: `curl -sk -o /dev/null -w '%{http_code}' "$BASE/api/subscription-plans"`
   returns `401` without a token; restart the app and repeat step 6 — the subscription is still
   there because it lives in Maxio, not in the in-memory database. Set `Maxio__BaseUrl` in the
   environment to exercise the verbatim base-address override; set it to a deliberately wrong
   host to see a `502` with a logged Maxio transport error.

8. Run the credential-free unit tests:

   ```bash
   DOTNET_ROLL_FORWARD=Major dotnet test tests/FunctionalTests/FunctionalTests.csproj \
     --filter "FullyQualifiedName~SubscriptionBilling"
   ```

## Error mapping

`400` missing plan handle, `401` no token, `502` Maxio rejected the request (for example an
unknown plan handle) or could not be reached — the Maxio error detail is returned and the full
error is logged. `503` means missing Maxio configuration; `500` an unexpected failure. No
credentials are ever logged or returned.
