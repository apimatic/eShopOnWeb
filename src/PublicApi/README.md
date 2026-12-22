# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription Billing (Maxio)

`SubscriptionEndpoints/` adds recurring-subscription billing on top of the one-time
Catalog → Basket → Order flow, with **Maxio Advanced Billing** as the billing system of
record. It is additive and parallel — the existing cart/checkout flow is untouched.

All endpoints are JWT-authenticated (the caller's identity comes from the token) and live
under `src/PublicApi`:

| Endpoint | Method | Description |
|----------|--------|-------------|
| `/api/subscription-plans` | GET | Lists the subscribable plans (products) and add-on components of the configured Maxio product family. |
| `/api/subscriptions` | POST | Ensures a Maxio customer exists for the caller and subscribes them to a plan. Optional body `{ "planHandle": "...", "components": [ { "handle": "...", "quantity": 100 } ] }`. Returns `201` when the enrollment is new, `200` (`created: false`) when the caller was already subscribed to that plan. |
| `/api/my-subscriptions` | GET | Lists the caller's subscriptions (plan, price, state, next billing date). Empty list if the caller has never enrolled; never creates anything. |

### Idempotency

Every eShopOnWeb user maps to one Maxio customer (`reference = eshop-user-{userId}`) and
every user+plan pair maps to one Maxio subscription
(`reference = eshop-sub-{userId}-{planHandle}`). Maxio enforces reference uniqueness, and
each create carries a `uniqueness_token`, so a double-clicked or retried Subscribe never
creates a second customer or subscription — the existing enrollment is returned instead.

### Configuration

Nothing about the Maxio site or catalog is hard-coded. Settings bind from the `Maxio:`
configuration section:

| Key | Env var | Purpose |
|-----|---------|---------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio Advanced Billing API key. |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; the API base is derived as `https://{subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family whose products are the subscribable plans. |
| `Maxio:BaseUrl` | — (optional) | When set, used verbatim as the API base address instead of deriving one from the subdomain. |
| `Maxio:DefaultProductHandle` | — (optional) | Plan used when a `POST /api/subscriptions` request omits `planHandle`. |

The `MAXIO_*` environment variables are bridged into the `Maxio:` section at startup
(see `Maxio/MaxioEnvironmentOverrides.cs`) and take precedence over appsettings/user-secrets
values for the same key. In development, credentials are typically supplied through
**user-secrets** (`dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" ...`),
which keeps them out of the repository.

The Maxio client (`src/Infrastructure/Maxio/`) and the enrollment service
(`src/Infrastructure/Subscriptions/`) follow the repo's layering: the API contract is
isolated behind `IMaxioBillingClient`, and `ISubscriptionService` owns the identity mapping
and idempotent enrollment flow. The Maxio REST contract used here (hosts, Basic auth,
reference lookups, `uniqueness_token`, pagination, error shapes) was verified against the
official Maxio API reference and a live sandbox site.

### Run & verify

```bash
# 1. Configure credentials (user-secrets keep them out of the repo), or export the
#    MAXIO_* environment variables — the app bridges those into the Maxio: section too.
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey"               "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain"            "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle"  "$MAXIO_DEFAULT_PRODUCT_FAMILY"
dotnet user-secrets set --project src/PublicApi "Maxio:DefaultProductHandle" "<default-plan-handle>"

# 2. Run the API (in-memory DB; no SQL Server LocalDB needed). Listens on https://localhost:53683.
cd src/PublicApi
UseOnlyInMemoryDatabase=true dotnet run --launch-profile PublicApi

# 3. Get a JWT for a seeded shopper (separate from the storefront cookie auth).
TOKEN=$(curl -sk -X POST https://localhost:53683/api/authenticate \
  -H "Content-Type: application/json" \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' | python3 -c "import sys,json;print(json.load(sys.stdin)['token'])")

# 4. Browse plans, subscribe, and confirm in the account.
curl -sk https://localhost:53683/api/subscription-plans -H "Authorization: Bearer $TOKEN"
curl -sk -X POST https://localhost:53683/api/subscriptions -H "Authorization: Bearer $TOKEN"   # 201, created:true
curl -sk -X POST https://localhost:53683/api/subscriptions -H "Authorization: Bearer $TOKEN"   # 200, created:false (idempotent)
curl -sk https://localhost:53683/api/my-subscriptions -H "Authorization: Bearer $TOKEN"
```

Run the automated tests with `dotnet test tests/PublicApiIntegrationTests`.