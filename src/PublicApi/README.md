# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive, JWT-authenticated subscription capability:

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Lists active plans in the configured Maxio product family. |
| `POST /api/subscriptions` | Subscribes the caller to `{ "planHandle": "..." }`; returns 201 on creation, 200 with the existing subscription on a repeat request. |
| `GET /api/my-subscriptions` | Lists the caller's Maxio subscriptions with plan, price, state and next billing date. |

Maxio is the billing system of record. The signed-in user id (the `nameid`/`ClaimTypes.NameIdentifier` JWT claim) is mapped to a deterministic Maxio customer reference (`eshop:{userId}`), so no separate database mapping is needed. Customer and subscription creation both send Maxio `uniqueness_token`s; repeated requests are reconciled against Maxio before creating anything.

### Configuration

Bind the `Maxio` section with these exact keys:

- `Maxio:ApiKey` — from `MAXIO_API_KEY`
- `Maxio:Subdomain` — from `MAXIO_SITE_SUBDOMAIN`
- `Maxio:ProductFamilyHandle` — from `MAXIO_DEFAULT_PRODUCT_FAMILY`
- `Maxio:BaseUrl` — optional; when set, used verbatim as the API base address instead of deriving `https://{subdomain}.chargify.com`

Never commit credential values. Load them into user secrets from the environment:

```bash
dotnet user-secrets set Maxio:ApiKey "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set Maxio:Subdomain "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set Maxio:ProductFamilyHandle "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

`Maxio__ApiKey`, `Maxio__Subdomain`, `Maxio__ProductFamilyHandle` and `Maxio__BaseUrl` environment variables also override configuration (useful in containers). Settings are validated at startup.

### Run locally without SQL Server

```bash
export DOTNET_ROLL_FORWARD=Major
export UseOnlyInMemoryDatabase=true
export ASPNETCORE_ENVIRONMENT=Development
dotnet run --project src/PublicApi/PublicApi.csproj --no-launch-profile \
  --urls "https://localhost:51843;http://localhost:51844"
```

The in-memory provider is for local verification only; restarting the process clears users and baskets. The Maxio customer/subscription mapping itself survives restarts because it lives in Maxio as a customer reference.

### Verify the flow

```bash
# 1. Get a JWT from PublicApi (the storefront cookie will not work here).
curl -k -X POST https://localhost:51843/api/authenticate \
  -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}'

# 2. Use the returned token for all three calls.
TOKEN='<token from step 1>'
curl -k https://localhost:51843/api/subscription-plans -H "Authorization: Bearer $TOKEN"

curl -k -X POST https://localhost:51843/api/subscriptions \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"planHandle":"eshop-pro"}'

curl -k https://localhost:51843/api/my-subscriptions -H "Authorization: Bearer $TOKEN"
```

Repeating the POST (including two simultaneous requests) returns the same subscription with `"created": false` and does not create a second Maxio customer or subscription. The seeded plans do not require a payment profile, so no card data is collected.

