# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions, alongside the existing basket and order flow. Maxio is the system of record;
nothing about subscriptions is stored in the eShopOnWeb databases. The API contract is the OpenAPI
specification in `maxio-spec/`.

| Endpoint (JWT bearer token required) | Purpose |
|---|---|
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` with `{"planHandle":"..."}` | Subscribe. `201` when created, `200` with `alreadySubscribed: true` when already held |
| `GET /api/my-subscriptions` | The caller's subscriptions: plan, price, state, next billing date |

### Configuration

| Key | Required | Meaning |
|---|---|---|
| `Maxio:ApiKey` | yes | API key |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site subdomain; calls go to `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are the plans |
| `Maxio:BaseUrl` | no | Used as the API base address instead. Needed for EU sites (`https://{site}.ebilling.maxio.com`) |

Locally, keep these in user secrets. From a shell that has the `MAXIO_*` variables (PowerShell):

```powershell
@{ 'Maxio:ApiKey' = $env:MAXIO_API_KEY
   'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
   'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY } |
  ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

User secrets are read only in the `Development` environment. Elsewhere use environment variables such as
`Maxio__ApiKey` or a secret store. Without these settings the host still starts, and only the three
endpoints above answer `503`.

### Behaviour worth knowing

- **Who is billed.** The Maxio customer `reference` is the caller's user name, lower-cased. The first name
  and last name Maxio requires are derived from the e-mail address.
- **No card capture.** Subscriptions are created with invoice billing (`remittance`). Plans that require a
  payment method are listed with `requiresPaymentMethod: true` and are refused with `422`.
- **No duplicates.** One live subscription per shopper per plan. A shopper may hold different plans at once;
  changing plan is not implemented. After a cancellation the shopper can subscribe again.
- **Errors.** `404` unknown plan, `422` refused by Maxio (with its reason), `503` not configured or Maxio
  not responding (safe to retry), `502` unexpected Maxio response.
