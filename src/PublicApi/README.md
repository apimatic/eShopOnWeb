# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing

Recurring subscriptions, with [Maxio Advanced Billing](../../maxio-spec/maxio/openapi.yaml) as the system of record. All endpoints need a bearer token from `POST /api/authenticate`; the token decides whose subscriptions are used.

| Endpoint | |
|---|---|
| `GET /api/subscription-plans` | The products of the configured product family |
| `POST /api/subscriptions` | Subscribes the caller: `{ "planHandle": "..." }`. `201` when created, `200` with the existing subscription when the caller already has that plan |
| `GET /api/my-subscriptions` | The caller's subscriptions, current ones first |

Errors: `400` missing plan, `404` plan not on offer, `422` refused by billing, `503` Maxio unreachable or misconfigured (see the log).

### Configuration

| Key | |
|---|---|
| `Maxio:ApiKey` | Required |
| `Maxio:Subdomain` | The site; required unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | Required |
| `Maxio:BaseUrl` | Optional API base address, used instead of `https://{subdomain}.chargify.com`, e.g. for sites in Maxio's EU environment |

Never put the API key in a file in this repository. For development, use user-secrets (PowerShell shown):

```powershell
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

Elsewhere, use environment variables such as `Maxio__ApiKey`. Without these settings the rest of the API works as usual.

### Design notes

- **No local tables.** Customers and subscriptions carry references derived from the user name (and plan). Maxio refuses duplicate references, which is what keeps double-clicks, retries and multiple instances from enrolling anyone twice.
- One live subscription per user and plan. Users can hold different plans at once, and can subscribe again after a subscription has ended.
- Subscriptions use `remittance` (invoice) collection, because Maxio refuses `automatic` collection without a payment method. That bypasses a plan's own "payment method required" setting, so such plans are refused by our code.
