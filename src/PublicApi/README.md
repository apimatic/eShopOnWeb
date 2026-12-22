# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Alongside the one-time commerce flow (Catalog → Basket → Order), this API exposes recurring
subscription billing with **Maxio Advanced Billing** (formerly Chargify) as the billing system
of record. Maxio holds the customers, plans (products), and subscriptions; each eShopOnWeb
Identity user is mapped to a Maxio customer through the user id, which Maxio enforces
uniqueness on (the customer `reference`).

### Endpoints (JWT-authenticated)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/subscription-plans` | Lists the subscribable plans (Maxio products in the configured product family; archived products are excluded). |
| POST | `/api/subscriptions` | Subscribes the authenticated user to a plan. Body: `{ "planHandle": "eshop-pro" }`. |
| GET | `/api/my-subscriptions` | Lists all subscriptions of the authenticated user (any state), so the account view can show history. |

`POST /api/subscriptions` is **idempotent**: it ensures a Maxio customer exists for the caller
(a double request never creates two customers), reuses an existing non-canceled subscription to
the same plan (`200 OK`), and only creates a new subscription (`201 Created`) when none exists.
New subscriptions are created with `payment_collection_method: remittance` (invoice-based
collection), so sign-up works without capturing a card — the seeded eShopOnWeb plans are
configured without card capture.

### Configuration

Settings bind from the `Maxio:` configuration section. **No credential values belong in the
repository** — supply them out-of-band:

| Key | Purpose |
|-----|---------|
| `Maxio:ApiKey` | Maxio API key (sent as the Basic-auth user name; password is `x`). |
| `Maxio:Subdomain` | Maxio site subdomain; the API base is derived as `https://{Subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | Handle of the product family that contains the plans (e.g. `eshop-subscribe`). |
| `Maxio:BaseUrl` | Optional. When set, used verbatim as the API base address instead of deriving one from the subdomain. |

In the **Development** environment, values are read from .NET user-secrets:

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "<your API key>"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "<your site subdomain>"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "<product family handle>"
```

In other environments, provide `Maxio__ApiKey`, `Maxio__Subdomain`,
`Maxio__ProductFamilyHandle` (and optionally `Maxio__BaseUrl`) as environment variables or via
your secret manager.

The demo catalog seeded on the Maxio sandbox site contains the `eshop-subscribe` product family
with the `eshop-pro` ($299.00/month) and `basic-plan` ($29.00/month) plans. Handles are stable
across Maxio re-seeds; numeric ids are not.

### Verifying the flow

```bash
# 1. Get a JWT for a seeded eShopOnWeb account (see AuthorizationConstants.DEFAULT_PASSWORD).
TOKEN=$(curl -sk -X POST https://localhost:53503/api/authenticate \
  -H "Content-Type: application/json" \
  -d '{"username":"demouser@microsoft.com","password":"<default password>"}' \
  | python -c "import sys,json; print(json.load(sys.stdin)['token'])")

# 2. List plans.
curl -sk https://localhost:53503/api/subscription-plans -H "Authorization: Bearer $TOKEN"

# 3. Subscribe (201 on first call, 200 with the same subscription afterwards).
curl -sk -X POST https://localhost:53503/api/subscriptions \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"planHandle":"eshop-pro"}'

# 4. See it in the account.
curl -sk https://localhost:53503/api/my-subscriptions -H "Authorization: Bearer $TOKEN"
```

