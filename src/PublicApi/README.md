# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

A parallel, JWT-authenticated subscription capability has been added to `PublicApi`:

| Endpoint | Description |
| --- | --- |
| `GET /api/subscription-plans` | Active plans from the configured Maxio product family |
| `POST /api/subscriptions` | Subscribe the caller to a plan; body `{"planHandle":"eshop-pro"}` |
| `GET /api/my-subscriptions` | The caller's subscriptions, plan/price/state/next billing date |

All three require `Authorization: Bearer <token>` from `POST /api/authenticate`. The caller's
user id is resolved from the JWT name claim through ASP.NET Identity and encoded into
deterministic Maxio references:

- customer reference: `eshop:{userId}`
- subscription reference: `eshop:{userId}:{planHandle}`

Maxio is the system of record. Lookups by reference make subscribing idempotent; the
service also serializes concurrent requests for the same user/plan, and retries the
lookup if Maxio rejects a racing duplicate reference. No local user-to-subscription
table is required (so the capability works with `UseOnlyInMemoryDatabase=true`).

Subscriptions are created with `payment_collection_method: remittance`: no card data
is collected or sent, and Maxio invoices the customer instead of attempting an
automatic charge.

### Configuration

Settings are bound from the `Maxio` configuration section using exactly these keys:

| Key | Source | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Load into .NET user-secrets; never commit it |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; derived API host is `https://{subdomain}.chargify.com` (or `https://{subdomain}.ebilling.maxio.com` when `MAXIO_ENVIRONMENT=EU`) |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Handle, never a numeric id |
| `Maxio:BaseUrl` | optional override | When set, used verbatim as the API base address |

Load the secrets locally with (values are read from the environment, never written to a
file in this repository):

```bash
dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

### Run and verify

```bash
export DOTNET_ROLL_FORWARD=Major
export ASPNETCORE_ENVIRONMENT=Development
export UseOnlyInMemoryDatabase=true
export ASPNETCORE_URLS='https://localhost:52763;http://localhost:52764'
dotnet run --project src/PublicApi/PublicApi.csproj --no-launch-profile

TOKEN=$(curl -s -X POST https://localhost:52763/api/authenticate \
  -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  | python -c 'import json,sys; print(json.load(sys.stdin)["token"])')

curl -s https://localhost:52763/api/subscription-plans -H "Authorization: Bearer $TOKEN"
curl -s -X POST https://localhost:52763/api/subscriptions -H "Authorization: Bearer $TOKEN" \
  -H 'Content-Type: application/json' -d '{"planHandle":"eshop-pro"}'
curl -s https://localhost:52763/api/my-subscriptions -H "Authorization: Bearer $TOKEN"
```

Repeating the `POST` returns the same subscription with `"created": false`.

### Maxio API contract sources

The implementation was checked against official Maxio sources:

- [Maxio Advanced Billing .NET SDK](https://github.com/maxio-com/ab-dotnet-sdk) — request paths and payloads: `POST /customers.json`, `GET /customers/lookup.json`, `GET /customers/{id}/subscriptions.json`, `GET /product_families/handle:{handle}/products.json`, `POST /subscriptions.json`, `GET /subscriptions/lookup.json`, Basic auth with `apiKey:x`, and host pattern `https://{subdomain}.chargify.com`.
- [Maxio subscription creation guide](https://docs.maxio.com/billing/subscriptions/configuration/creating-subscriptions/create-a-subscription) — Remittance collection method for subscriptions without a payment method.
- [Maxio subscription import fields](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions) — `payment_collection_method` values and unique references.
