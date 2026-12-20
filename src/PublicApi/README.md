# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive, JWT-authenticated capability alongside the existing one-time Catalog/Basket/Order flow. Maxio is the billing system of record; eShopOnWeb stores no subscription state locally.

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Lists active plans from the configured Maxio product family (handle/name/price/interval). |
| `POST` | `/api/subscriptions` | Body `{ "planHandle": "eshop-pro" }`. Ensures a Maxio customer exists, enrolls the shopper and returns plan, price, state and next billing date. |
| `GET` | `/api/my-subscriptions` | Lists the caller's subscriptions as reported by Maxio. |

### Configuration

Settings are bound from the `Maxio:` configuration section. No values are stored in this repository.

| Key | Source | Required |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Yes |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Yes unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Yes |
| `Maxio:BaseUrl` | optional override | No; when set, used verbatim instead of deriving `https://{subdomain}.chargify.com` |

Load the sandbox credentials into .NET user-secrets (Development) without committing them:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
# Optional, for an EU/gateway site:
# dotnet user-secrets set "Maxio:BaseUrl" "$MAXIO_BASE_URL" --project src/PublicApi
```

In hosted environments the equivalent environment variables are `Maxio__ApiKey`, `Maxio__Subdomain`, `Maxio__ProductFamilyHandle` and `Maxio__BaseUrl`.

### Idempotency and consistency

- The Maxio customer `reference` is `eshoponweb:user:{userId}`, so a user maps to exactly one customer even if the UI submits twice. A duplicate create is reconciled with `GET /customers/lookup.json`.
- Subscription creation uses a deterministic `uniqueness_token` per user, plan and UTC minute; Maxio returns HTTP 409 for a repeated token, which is reconciled with `GET /subscriptions/lookup.json` rather than retried. A new minute yields a new token, so resubscribing after a cancellation is not blocked.
- A per-user process lock serializes the read-check-create sequence; Maxio's uniqueness token covers concurrent app instances.
- The subscription is read back with `GET /subscriptions/{id}.json` so the response reports the authoritative state.
- Signup uses invoice-based collection (`remittance`, falling back to legacy `invoice`): no card details, no 3-DS, no PCI scope in this flow.
- Billing API concurrency is capped at 4 requests and transient 429/5xx responses are retried with backoff.

### Local verification

```bash
export DOTNET_ROLL_FORWARD=Major
export ASPNETCORE_ENVIRONMENT=Development
export UseOnlyInMemoryDatabase=true
dotnet run --project src/PublicApi --no-launch-profile --urls "https://localhost:52223;http://localhost:52224"

# Get a bearer token from PublicApi (the Web cookie does not work here)
curl -k -X POST https://localhost:52223/api/authenticate \
  -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}'

curl -k https://localhost:52223/api/subscription-plans -H "Authorization: Bearer $TOKEN"
curl -k -X POST https://localhost:52223/api/subscriptions -H "Authorization: Bearer $TOKEN" \
  -H 'Content-Type: application/json' -d '{"planHandle":"eshop-pro"}'
curl -k https://localhost:52223/api/my-subscriptions -H "Authorization: Bearer $TOKEN"
```

Unit tests for the orchestration and mapping (no live Maxio calls):

```bash
dotnet test tests/PublicApiIntegrationTests/PublicApiIntegrationTests.csproj \
  --filter "FullyQualifiedName~Subscriptions"
```
