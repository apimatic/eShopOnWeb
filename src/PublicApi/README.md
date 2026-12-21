# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing with Maxio Advanced Billing

The subscription endpoints are an **additive** capability alongside the existing one-time catalog/basket/order flow. Maxio is the billing system of record; no local
user-to-subscription table is needed. The link to an eShopOnWeb user is expressed as stable Maxio *references* derived from the Identity user id:

- customer reference: `eshop-user:{userId}`
- subscription reference: `eshop-sub:{userId}:{planHandle}`

Maxio enforces a unique customer reference. For a subscribe request we look up the subscription reference first, so a double-click or a retry after a lost response returns the
existing subscription instead of creating a second one. Every Maxio create also carries a deterministic `uniqueness_token`; a 409 is reconciled by reading the resource back, never by
blind retry. Invoice billing (`remittance` on Relationship Invoicing sites, `invoice` on statements sites) is selected from the site settings, so no card capture or 3-DS is required
for plans that do not require a payment method.

### Configuration

Settings are bound from the `Maxio:` configuration section only. No Maxio values are stored in `appsettings*.json`, launch profiles, or source:

| Config key | Source environment variable | Required |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | yes |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | yes, unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | yes |
| `Maxio:BaseUrl` | optional override | no; when set, used verbatim instead of deriving `https://{subdomain}.chargify.com` |

Load the credentials into .NET user-secrets (the values stay in your user profile, outside this repository):

```bash
dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
# Optional, for an API Gateway or a non-default domain:
# dotnet user-secrets set 'Maxio:BaseUrl' "$MAXIO_BASE_URL" --project src/PublicApi
```

Missing settings fail fast at startup with a message naming the missing key. Use a Maxio **sandbox** site for development and testing.

### Endpoints

All three are JWT-authenticated against PublicApi; the storefront cookie does not work here.

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Active plans from the configured Maxio product family |
| `POST` | `/api/subscriptions` | Subscribe the caller to a plan (`{"planHandle": "..."}`) |
| `GET` | `/api/my-subscriptions` | Caller's subscriptions, with plan, price, state and next billing date |

### Run and verify

From the repository root (bind only to your assigned port block; the default `launchSettings` ports are 52603/52604):

```bash
DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true ASPNETCORE_ENVIRONMENT=Development \
  dotnet run --project src/PublicApi/PublicApi.csproj --no-launch-profile \
  --urls 'https://localhost:52603;http://localhost:52604'
```

Get a bearer token from PublicApi's own authenticate endpoint, then call the subscription endpoints:

```bash
TOKEN=$(curl -sS -X POST 'https://localhost:52603/api/authenticate' \
  -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  | python -c 'import json,sys; print(json.load(sys.stdin)["token"])')

curl -sS 'https://localhost:52603/api/subscription-plans' \
  -H "Authorization: Bearer $TOKEN"
curl -sS -X POST 'https://localhost:52603/api/subscriptions' \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"planHandle":"eshop-pro"}'
curl -sS 'https://localhost:52603/api/my-subscriptions' \
  -H "Authorization: Bearer $TOKEN"
```

A first successful `POST` returns `201 Created` with `"created": true`; repeating the same request returns `200 OK` with `"created": false` and the same Maxio subscription id.
Use any other handle from the plans response (for example the seeded `basic-plan`) for an additional subscription.

The in-memory database keeps Identity users only for one process lifetime. With a persistent identity database the user ids — and therefore the Maxio references — remain stable
across restarts.
