# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive, parallel capability for subscribing signed-in shoppers to recurring plans.
Maxio remains the system of record; the existing basket/checkout flow is unchanged.

### Endpoints

All three are JWT-authenticated (bearer token from `POST /api/authenticate`):

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Lists card-less active plans from the configured Maxio product family. |
| `POST` | `/api/subscriptions` | Body `{ "planHandle": "eshop-pro" }`. Ensures a Maxio customer, enrolls the shopper, returns plan/price/state/next billing date. `201` on first subscribe, `200` on a repeated subscribe. |
| `GET` | `/api/my-subscriptions` | Lists the signed-in shopper's subscriptions with their state and next billing date. |

### Configuration

Settings are read from the `Maxio` configuration section. Values are loaded from
.NET user-secrets (Development) or environment variables using the standard double
underscore mapping (deployment). No credential or site value is checked into this repo.

| Key | Source environment variable | Required |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | yes |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | yes unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | yes |
| `Maxio:BaseUrl` | `Maxio__BaseUrl` (optional) | no — if set, used verbatim instead of deriving from the subdomain |

The derived host is `https://{subdomain}.chargify.com` for the US environment (the
default); `MAXIO_ENVIRONMENT=EU` selects `https://{subdomain}.ebilling.maxio.com`.

To load local secrets from the provided environment variables:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

### Idempotency and payment collection

* The Maxio customer `reference` is `eshoponweb:customer:{userName}` and the subscription
  `reference` is `eshoponweb:subscription:{userName}:{planHandle}`, both derived from the
  JWT identity. No local userId-to-subscription table is needed.
* Every money-moving Maxio POST carries a deterministic `uniqueness_token` derived from
  the logical reference (Maxio's documented duplicate-prevention mechanism). A repeated
  request is reconciled by reference lookup rather than blind retry; an in-process gate
  also serializes concurrent subscribe calls for the same user and plan.
* Seeded plans do not require a payment method. The API selects `remittance` or `invoice`
  collection from the Maxio site's `relationship_invoicing_enabled` flag, so no card
  capture or 3-DS step is involved.
* The next billing date is projected from Maxio's `current_period_ends_at` (falling back
  to `next_assessment_at`).

### Verify locally

```bash
# SDK/runtime on this machine: allow the installed .NET 10 SDK to run net8.0 projects.
export DOTNET_ROLL_FORWARD=Major

dotnet test tests/PublicApiUnitTests/PublicApiUnitTests.csproj

ASPNETCORE_ENVIRONMENT=Development \
ASPNETCORE_URLS="https://localhost:52563;http://localhost:52564" \
UseOnlyInMemoryDatabase=true \
dotnet run --project src/PublicApi --no-launch-profile

# In another shell (use -k only if the dev cert is not trusted):
TOKEN=$(curl -sk -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  https://localhost:52563/api/authenticate | python -c 'import sys,json;print(json.load(sys.stdin)["token"])')

curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:52563/api/subscription-plans
curl -sk -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"planHandle":"eshop-pro"}' https://localhost:52563/api/subscriptions
curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:52563/api/my-subscriptions
```

Posting the same `planHandle` twice returns `200` with the same Maxio subscription id.
The in-memory database loses seeded users on restart; Maxio data persists, so the
username-based references still resolve after a restart once a token is obtained again.
