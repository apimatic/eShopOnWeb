# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions are an additive capability alongside the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the billing system of record; every Maxio call in `Subscriptions/Maxio/MaxioClient.cs` follows `maxio-spec/maxio/openapi.yaml` (paths, wrappers, errors, Basic auth and server URL templating).

### Endpoints

All endpoints require a JWT bearer token from `POST /api/authenticate` (the storefront cookie does not work here).

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Plans (Maxio products) in the configured product family, excluding archived products. Cached for 5 minutes. |
| `POST` | `/api/subscriptions` | Subscribe the authenticated user to `{ "planHandle": "<handle>" }`. Returns `201` with `created: true`, or `200` with `created: false` when an existing subscription is returned. |
| `GET` | `/api/my-subscriptions` | The authenticated user's subscriptions, with plan, price, state and next billing date from Maxio. |

### Configuration

Settings are bound from the `Maxio` section (no values are stored in this repository):

| Key | Development source | Purpose |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` → .NET user-secrets | API key (Basic auth username; password is `x` per spec). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` → user-secrets | Site subdomain used in the spec's `https://{site}.chargify.com` server template. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` → user-secrets | Stable handle of the family that contains the plans; numeric IDs are never used. |
| `Maxio:BaseUrl` | Optional configuration override | Used verbatim instead of the subdomain-derived URL (or `Maxio__BaseUrl`). |

`MAXIO_ENVIRONMENT` is supplied by the sandbox harness (for example, the site's region) and is not bound as a setting; the site identified by `MAXIO_SITE_SUBDOMAIN` is the target, and all development/testing must use a sandbox site.

### Idempotency

The authenticated user name is projected into a Maxio customer `reference` (`eshop-web:<user>`), and each user/plan pair into a subscription `reference`. Maxio enforces reference uniqueness. `SubscriptionService` looks up before creating, serialises concurrent requests per reference, and re-reads the winner after a `422` duplicate-reference response. A double-click therefore returns the same subscription instead of creating a second one — even if the in-memory eShop database is restarted, because the mapping lives in Maxio references rather than a local table.

Plans do not require a payment profile, so subscriptions use the spec-defined `remittance` collection method; no card capture or 3-D Secure step is involved.

### Verification

Run the app with the in-memory database (no SQL Server required):

```bash
export UseOnlyInMemoryDatabase=true
export DOTNET_ROLL_FORWARD=Major
dotnet run --project src/PublicApi/PublicApi.csproj --urls https://localhost:52203
```

Then, from another terminal, obtain a token and exercise the flow (replace the port with one inside your assigned port block):

```bash
TOKEN=$(curl -sk -X POST https://localhost:52203/api/authenticate \
  -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' | python -c 'import json,sys;print(json.load(sys.stdin)["token"])')
curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:52203/api/subscription-plans
curl -sk -X POST -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"planHandle":"eshop-pro"}' https://localhost:52203/api/subscriptions
curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:52203/api/my-subscriptions
```

Repeat the `POST` to confirm `created: false` and the same subscription id. Automated coverage lives in `tests/PublicApiIntegrationTests/SubscriptionEndpoints` (`dotnet test tests/PublicApiIntegrationTests/PublicApiIntegrationTests.csproj`).
