# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive, JWT-authenticated subscription capability:

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Plans from the configured Maxio product family |
| `POST` | `/api/subscriptions` | Enroll the caller in `{ "planHandle": "..." }` |
| `GET` | `/api/my-subscriptions` | Caller's subscriptions with live Maxio state |

Maxio is the system of record. Every upstream path, parameter, request/response
field, auth scheme and error shape is taken from `maxio-spec/maxio/openapi.yaml`.
The Maxio customer reference is `eshop:<token username>` (stable even when the
in-memory Identity store is re-seeded); the local `UserSubscriptions` table is an
idempotency index and is backed by the `AddUserSubscriptions` migration. Repeated
or concurrent subscribe calls for the same user and plan return the existing
subscription rather than creating a second one.

### Configuration

Bind these keys from the `Maxio` configuration section. In Development they are
stored in .NET user-secrets; never put their values in `appsettings*.json` or any
other file in this repository:

| Key | Source environment variable |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional verbatim override; when absent, `https://{subdomain}.chargify.com` is used |

Example (run from the repository root; values are read from the environment and
are not echoed):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

### Manual verification

Run with `ASPNETCORE_ENVIRONMENT=Development` and `UseOnlyInMemoryDatabase=true`
(no LocalDB required), then:

```bash
# 1. Get a bearer token from this API (the Web host's cookie does not work here)
TOKEN=$(curl -sk -X POST https://localhost:52263/api/authenticate \
  -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' | python -c 'import json,sys;print(json.load(sys.stdin)["token"])')

# 2. Browse plans
curl -sk https://localhost:52263/api/subscription-plans -H "Authorization: Bearer $TOKEN"

# 3. Subscribe (repeat the call: the same subscription id is returned)
curl -sk -X POST https://localhost:52263/api/subscriptions \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"planHandle":"eshop-pro"}'

# 4. Confirm in the account view
curl -sk https://localhost:52263/api/my-subscriptions -H "Authorization: Bearer $TOKEN"
```

The subscribe response includes the plan, price, state and next billing date
(`current_period_ends_at` in the Maxio contract).
