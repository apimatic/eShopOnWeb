# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive capability alongside the existing catalog/basket/order flow. Maxio is the
billing system of record; the API only reads its catalog and subscription state. Every
Maxio path, parameter, wire field, auth scheme and server template used here comes from
`maxio-spec/maxio/openapi.yaml`.

### Endpoints (all require a JWT bearer token)

| Method | Route | Purpose |
| ------ | ----- | ------- |
| `GET` | `/api/subscription-plans` | Active plans from the configured Maxio product family |
| `POST` | `/api/subscriptions` | Subscribe the caller to `{ "planHandle": "..." }` |
| `GET` | `/api/my-subscriptions` | The caller's subscriptions, as reported by Maxio |

`POST` returns the plan, price, state and next billing date. It is idempotent: the
Maxio customer reference is derived from the JWT user name, and the subscription
reference from the user name plus plan handle. Repeating a subscribe returns the same
subscription rather than creating another one, including when two requests race.

### Configuration

Bind these keys from the `Maxio:` section; never commit their values:

- `Maxio:ApiKey` — from `MAXIO_API_KEY`
- `Maxio:Subdomain` — from `MAXIO_SITE_SUBDOMAIN`
- `Maxio:ProductFamilyHandle` — from `MAXIO_DEFAULT_PRODUCT_FAMILY`
- `Maxio:BaseUrl` — optional; when set, used verbatim instead of the spec's
  `https://{site}.chargify.com` server template

Load them into user-secrets from the environment, for example:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

`Maxio__ApiKey`, `Maxio__Subdomain`, `Maxio__ProductFamilyHandle` and `Maxio__BaseUrl`
environment variables work as overrides as well.

### Local verification

```bash
dotnet dev-certs https --check
DOTNET_ROLL_FORWARD=Major dotnet build eShopOnWeb.sln
ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major \
  ASPNETCORE_URLS='https://localhost:51743;http://localhost:51744' \
  dotnet run --project src/PublicApi/PublicApi.csproj --no-build --no-launch-profile
```

In another shell (use the HTTPS port from your assigned port block):

```bash
TOKEN=$(curl -sS -X POST https://localhost:51743/api/authenticate \
  -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  | python -c 'import json,sys; print(json.load(sys.stdin)["token"])')

curl -sS https://localhost:51743/api/subscription-plans -H "Authorization: Bearer $TOKEN"
curl -sS -X POST https://localhost:51743/api/subscriptions \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"planHandle":"eshop-pro"}'
curl -sS https://localhost:51743/api/my-subscriptions -H "Authorization: Bearer $TOKEN"
```

`Pass@word1` is the repository's seeded demo password, not a Maxio credential. The
in-memory database loses its users on restart, so re-authenticate after restarting the
API. Maxio references are stable across restarts, so a repeat subscribe still returns
the existing subscription.
