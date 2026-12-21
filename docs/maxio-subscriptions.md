# Maxio subscription billing (PublicApi)

An additive capability alongside the existing one-time catalog → basket → order flow.
Maxio Advanced Billing is the system of record; the app stores no billing data locally.

## Endpoints (JWT required)

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/api/subscription-plans` | Lists non-archived products in the configured Maxio product family, including the default price point and whether a payment method is required. |
| POST | `/api/subscriptions` | Subscribes the authenticated user. Optional body `{ "planHandle": "..." }`; when omitted, the highest-priced plan that needs no payment method is chosen. Returns `201` for a new subscription, `200` with `alreadyExisted: true` for a repeat. |
| GET | `/api/my-subscriptions` | Lists the authenticated user's Maxio subscriptions with plan, price, state and next billing date. |

The caller's identity comes from the JWT `name` claim; no user id is accepted in a request body.

## Configuration

Values are bound from the `Maxio` section only:

- `Maxio:ApiKey` ← `MAXIO_API_KEY`
- `Maxio:Subdomain` ← `MAXIO_SITE_SUBDOMAIN`
- `Maxio:ProductFamilyHandle` ← `MAXIO_DEFAULT_PRODUCT_FAMILY`
- `Maxio:BaseUrl` ← optional override; when set it is used verbatim instead of deriving `https://{subdomain}.chargify.com`.

Load them into user-secrets (never into files in this repository):

```bash
export DOTNET_ROLL_FORWARD=Major
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
# optional: dotnet user-secrets set "Maxio:BaseUrl" "$MAXIO_BASE_URL" --project src/PublicApi/PublicApi.csproj
```

Hosted deployments can supply the same keys as `Maxio__ApiKey`, `Maxio__Subdomain`,
`Maxio__ProductFamilyHandle` and `Maxio__BaseUrl` environment variables.

## Idempotency

Maxio's documented reference fields carry the application identity:

- `customer.reference = "eshop:{email}"` — one Maxio customer per eShop user.
- `subscription.reference = "eshop:{email}:subscription:{planHandle}"` — one subscription per user and plan.

Subscribe first looks up those references, then creates only what is missing. Every `POST` also
carries a `uniqueness_token`. If two requests race, a `409`/reference-conflict response is
recovered by re-reading the reference, so both callers receive the same subscription and only one
is created. Subscriptions use `payment_collection_method: "remittance"` (or `"invoice"` on legacy
sites) so no card capture or 3-DS flow is needed.

## Running locally

```bash
export DOTNET_ROLL_FORWARD=Major
export UseOnlyInMemoryDatabase=true
export ASPNETCORE_ENVIRONMENT=Development
export ASPNETCORE_URLS='https://localhost:52403;http://localhost:52404'
dotnet run --project src/PublicApi/PublicApi.csproj --no-launch-profile
```

The in-memory database loses its data on restart; identity users are re-seeded with new ids, but
the JWT `name` claim (email) is stable, so Maxio references remain valid across restarts.

Then get a bearer token from `POST /api/authenticate` and call the three endpoints. The seeded
demo credentials are in `AuthorizationConstants.DEFAULT_PASSWORD` and the seeded usernames are
`demouser@microsoft.com` / `admin@microsoft.com` (see `AppIdentityDbContextSeed`).
