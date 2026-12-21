# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive, parallel capability: the catalog → basket → order flow is unchanged.
Maxio remains the system of record for customers, plans, prices and subscriptions.

The capability exposes three JWT-protected endpoints:

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Plans from the configured Maxio product family (handle, name, price, interval). |
| `POST` | `/api/subscriptions` | Body `{"planHandle":"<handle>"}`. Ensures a Maxio customer for the caller, enrolls them, returns plan/price/state/next billing date. `created: true` on the first subscribe, `false` when an existing subscription is returned. |
| `GET` | `/api/my-subscriptions` | All Maxio subscriptions belonging to the caller's customer reference. |

The identity comes from the bearer token (not from the request body). The account is mapped
to a Maxio customer by a stable `reference`, and each (account, plan) pair has a stable
subscription `reference`, so a repeated or concurrent subscribe returns the existing
Maxio subscription instead of creating a second one.

### Configuration

Settings are bound from the `Maxio` configuration section:

| Key | Source | Required |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | yes |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | yes, unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | yes |
| `Maxio:BaseUrl` | optional override; used verbatim when present | no |

No values are stored in this repository. Local development uses .NET user-secrets, which
are stored outside the repository in the user profile:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
# Optional, only when an explicit base address is needed:
dotnet user-secrets set "Maxio:BaseUrl" "$MAXIO_BASE_URL" --project src/PublicApi/PublicApi.csproj
```

Plans are resolved by handle at request time; no Maxio numeric IDs or catalog values are
hard-coded. Plans that require a payment method are listed but cannot be subscribed to
through these endpoints. On Relationship Invoicing sites the subscription is created with
`payment_collection_method: remittance` (invoiced, no automatic charge); on statement
sites it uses `invoice`. No card data is collected or sent.

### Running and verifying locally

The machine may only have a newer SDK/runtime than the `net8.0` target, and SQL LocalDB
may be unavailable:

```bash
export DOTNET_ROLL_FORWARD=Major
export ASPNETCORE_ENVIRONMENT=Development
export UseOnlyInMemoryDatabase=true
dotnet build src/PublicApi/PublicApi.csproj
dotnet run --project src/PublicApi/PublicApi.csproj --no-build --no-launch-profile \
  --urls "https://localhost:52303;http://localhost:52304"
```

The in-memory database loses its contents on restart and ignores migrations; no local
userId-to-subscription state is required, because the mapping lives in Maxio.

Get a bearer token from the PublicApi authenticate endpoint (the storefront cookie does
not work here), then call the endpoints:

```bash
BASE=https://localhost:52303
TOKEN=$(curl -sk -X POST "$BASE/api/authenticate" -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  | python -c "import sys,json; print(json.load(sys.stdin)['token'])")

curl -sk "$BASE/api/subscription-plans" -H "Authorization: Bearer $TOKEN"
curl -sk -X POST "$BASE/api/subscriptions" -H "Authorization: Bearer $TOKEN" \
  -H 'Content-Type: application/json' -d '{"planHandle":"<a plan handle from the list>"}'
curl -sk "$BASE/api/my-subscriptions" -H "Authorization: Bearer $TOKEN"
```

Use `-k` only when the local HTTPS development certificate is not trusted
(`dotnet dev-certs https --check`). Repeat the `POST` twice: the second response has
`created: false` and the same subscription id.
