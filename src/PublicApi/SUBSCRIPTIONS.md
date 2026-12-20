# Maxio subscription billing (PublicApi)

An additive, parallel capability alongside the existing catalog → basket → order flow.
Maxio Advanced Billing is the system of record; a small local table maps an eShopOnWeb
user to their Maxio customer/subscription so repeat requests are idempotent.

## Endpoints

All three endpoints require a JWT from `POST /api/authenticate`:
`Authorization: Bearer <token>`. The user identity is taken from the token, never from
the request body.

| Method | Route | Description |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Active plans (Maxio products) in the configured product family. |
| `POST` | `/api/subscriptions` | Enrolls the current user: `{ "planHandle": "<plan-api-handle>" }`. |
| `GET` | `/api/my-subscriptions` | Current user's subscriptions, refreshed from Maxio (state, price, next billing date). |

`POST /api/subscriptions` returns `201 Created` with plan, price, state, next billing date,
Maxio customer/subscription IDs, and the stable reference. It is safe to repeat: a
double-click returns the same subscription. Unknown plans return `404`, missing
`planHandle` returns `400`, upstream Maxio failures return `502`.

## Configuration

Bind these keys from the `Maxio` configuration section (no values are stored in this repo):

- `Maxio:ApiKey` — from `MAXIO_API_KEY`
- `Maxio:Subdomain` — from `MAXIO_SITE_SUBDOMAIN`
- `Maxio:ProductFamilyHandle` — from `MAXIO_DEFAULT_PRODUCT_FAMILY`
- `Maxio:BaseUrl` — optional; when set, used verbatim as the API base address instead of
  deriving `https://<subdomain>.chargify.com`

In Development, load them into user-secrets (names only shown here):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

Outside Development, supply the same keys via environment variables
(`Maxio__ApiKey`, etc.) or your configuration provider. The app fails fast at startup
if required keys are missing.

## Idempotency and failure handling

- Customer reference: `eshop-user:<userId>`; subscription reference:
  `eshop-subscription:<userId>:<planHandle>`. Both are looked up before creation.
- Every Maxio mutation carries a top-level `uniqueness_token`. A deterministic token
  (derived from the stable reference) collapses concurrent retries into Maxio's
  duplicate-prevention `409`; the service then reads the resource back by reference.
  If no resource exists, a fresh token is used once, because Maxio spends a token even
  when a request fails validation.
- A unique index on `(UserId, PlanHandle)` plus an in-process per-reference lock provide
  a second line of defence. The local table is a cache: Maxio state is read back on
  subscribe and on account reads.
- Subscriptions use `payment_collection_method: "remittance"` (invoice), matching plans
  that do not require card capture/3-DS.

## SQL schema

`SubscriptionContext` owns the `UserSubscriptions` table and a dedicated migration
history table. For SQL Server, run the app once (it calls `MigrateAsync()` during
startup). With `UseOnlyInMemoryDatabase=true` no migration is needed, and the mapping
lives only for the lifetime of the process; subscriptions themselves remain in Maxio
and can be recovered by their stable references.

## Verify locally

Run with the in-memory database and .NET SDK roll-forward:

```bash
export UseOnlyInMemoryDatabase=true
export DOTNET_ROLL_FORWARD=Major
dotnet run --project src/PublicApi/PublicApi.csproj
```

Then, in another terminal (use the port assigned to your workspace; defaults shown):

```bash
TOKEN=$(curl -sk -X POST -H 'Content-Type: application/json' \
  --data '{"Username":"demouser@microsoft.com","Password":"Pass@word1"}' \
  https://localhost:51923/api/authenticate | jq -r .token)

curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:51923/api/subscription-plans
curl -sk -X POST -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  --data '{"PlanHandle":"<handle-from-plans-response>"}' https://localhost:51923/api/subscriptions
curl -sk -X POST -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  --data '{"PlanHandle":"<same-handle>"}' https://localhost:51923/api/subscriptions
curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:51923/api/my-subscriptions
```

The two POSTs must return the same `maxioSubscriptionId`, and the final GET must list
that subscription with `state`, `price`, and `nextBillingAt` populated.
