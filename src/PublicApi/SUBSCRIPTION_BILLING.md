# Maxio subscription billing — verification guide

An additive capability on `PublicApi`; the existing Catalog → Basket → Order flow is unchanged.
Maxio Advanced Billing is the system of record. All plans, prices, customers and subscriptions
are read from Maxio; no catalog handle, ID or credential is hard-coded in the build.

## Endpoints (JWT bearer required)

| Method | Route | Purpose |
|---|---|---|
| GET | `/api/subscription-plans` | Active subscribeable plans in the configured Maxio product family (price, interval). |
| POST | `/api/subscriptions` | Body: `{"productHandle":"eshop-pro"}`. Enrolls the token's user; safe to retry. |
| GET | `/api/my-subscriptions` | The token's user's subscriptions, with state, price and next billing date. |

`POST` returns `201 Created` for a new enrollment and `200 OK` (same subscription id) for a
replay. Identity comes from the bearer token, never from the request body.

## One-time setup

```bash
# Credentials are supplied by the sandbox environment; only names are referenced here.
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
# Optional: dotnet user-secrets set "Maxio:BaseUrl" "<verbatim base URL>" --project src/PublicApi/PublicApi.csproj
```

User-secrets live outside the repository. When `Maxio:BaseUrl` is unset, the base URL is derived
from `Maxio:Subdomain` using `MAXIO_ENVIRONMENT` (US → `chargify.com`, EU → `ebilling.maxio.com`).
Do not put credential values into `appsettings*.json`, launch profiles or scripts.

## Run and verify

1. Build/start (the SDK rolls forward to the installed major; in-memory DB avoids LocalDB):

   ```bash
   export DOTNET_ROLL_FORWARD=Major
   export UseOnlyInMemoryDatabase=true
   export ASPNETCORE_ENVIRONMENT=Development
   export ASPNETCORE_URLS='https://localhost:51783;http://localhost:51784'
   dotnet run --no-build --project src/PublicApi/PublicApi.csproj
   ```

   Ports 51783/51784 are the PublicApi launch-profile ports; stop any previous instance before restarting.

2. Get a bearer token from PublicApi (the storefront cookie does not work here):

   ```bash
   curl -k -s -H 'Content-Type: application/json' \
     -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
     https://localhost:51783/api/authenticate
   ```

   Copy the `token` value into `TOKEN` in the commands below.

3. List plans — expect `eshop-pro` at 29900 cents and `basic-plan` at 2900 cents:

   ```bash
   curl -k -s -H "Authorization: Bearer $TOKEN" https://localhost:51783/api/subscription-plans
   ```

4. Subscribe and repeat the same POST (double-click check). The first returns `201`, the second
   `200` with the **same** subscription id, state `active`, plan/price and `nextBillingAt`:

   ```bash
   curl -k -i -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
     -d '{"productHandle":"eshop-pro"}' https://localhost:51783/api/subscriptions
   curl -k -i -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
     -d '{"productHandle":"eshop-pro"}' https://localhost:51783/api/subscriptions
   ```

5. Confirm it in the account view, then in Maxio itself using the returned `customerId`:

   ```bash
   curl -k -s -H "Authorization: Bearer $TOKEN" https://localhost:51783/api/my-subscriptions
   curl -s -u "$MAXIO_API_KEY:X" -H 'Accept: application/json' \
     "https://${MAXIO_SITE_SUBDOMAIN}.chargify.com/customers/<customerId>/subscriptions.json?per_page=200"
   ```

6. Negative checks: omitting the bearer token gives `401`; an unknown/card-required plan gives
   `400`; a different seeded user (`admin@microsoft.com`) sees an empty `/api/my-subscriptions`.

## Implementation notes

- Customer mapping uses a stable Maxio `reference` (`eshop-user:<userId>`), and each plan enrollment
  uses `eshop-sub:<userId>:<planHandle>`. Before creating, the service reconciles by reference and by
  listing the customer's subscriptions; every POST carries a deterministic `uniqueness_token`. A
  `409` duplicate or a timeout is reconciled by reading the resource back, never by blind retry.
- Requests are capped at 4 concurrent Maxio calls with backoff on `429`; a create is verified by
  reading the subscription back. The payment collection method is derived from `GET /site.json`
  so the build works with both relationship-invoicing and legacy statement sites.
- Only plans with `require_credit_card: false` and no archived date are offered, so enrollment needs
  no card capture or 3-DS.
- `UseOnlyInMemoryDatabase=true` reseeds users on each restart with new ids. With in-memory identity
  storage a restart therefore maps to a *new* Maxio customer; use the SQL-backed identity store in
  production for a stable user id.
- Focused tests: `dotnet test tests/PublicApiIntegrationTests/PublicApiIntegrationTests.csproj \
  --filter FullyQualifiedName~Subscriptions`.
