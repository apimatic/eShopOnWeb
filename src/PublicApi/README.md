# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscriptions

Recurring plans, billed by [Maxio Advanced Billing](https://developers.maxio.com/http/advanced-billing-api). All endpoints require a bearer token from `POST /api/authenticate`; the user is taken from the token.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans of the configured product family |
| `POST /api/subscriptions` | Subscribe: `{ "planHandle": "<handle>" }`. `201` when created, `200` with `alreadySubscribed: true` when the user already holds a live subscription to that plan |
| `GET /api/my-subscriptions` | The user's subscriptions, live ones first, including ended ones |

Errors: `400` malformed request, `401` not authenticated, `404` unknown plan, `422` plan needs a payment method or Maxio refused, `503` Maxio unreachable or not configured (safe to retry).

### Configuration

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key. A secret: never put it in a file in this repository |
| `Maxio:Subdomain` | Site name, as in `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Handle of the product family whose products are offered |
| `Maxio:BaseUrl` | Optional. Used as the API base address instead of the one derived from the subdomain, for example `https://{site}.ebilling.maxio.com` for EU-hosted sites |

For development, store them in user-secrets (loaded only when `ASPNETCORE_ENVIRONMENT=Development`). Elsewhere, use environment variables (`Maxio__ApiKey`, ...) or a key vault. In PowerShell, from the repository root:

```powershell
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

### Behaviour worth knowing

- Nothing is stored locally; Maxio is the only record. Customers and subscriptions carry a `reference` derived from the user name and plan, which Maxio keeps unique. That is what prevents duplicates across double-clicks, retries, restarts and multiple instances.
- A user can hold several plans at once, but only one live subscription per plan. After it ends, they can subscribe again.
- Subscriptions are created with `payment_collection_method: remittance`: Maxio invoices the customer, as the shop does not capture cards. Plans that require a payment method are listed with `requiresPaymentMethod: true` and refused on subscribe.
