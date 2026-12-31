# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions, alongside the one-time Catalog → Basket → Order flow. Maxio is the only
store of record: nothing about subscriptions is saved in the eShop databases.

| Endpoint | Purpose |
|---|---|
| `GET /api/subscription-plans` | Plans in the configured product family, cheapest first |
| `POST /api/subscriptions` with `{"planHandle":"..."}` | Subscribe the signed-in user. `201` when created, `200` with `alreadySubscribed: true` when they already hold the plan |
| `GET /api/my-subscriptions` | The signed-in user's subscriptions: plan, price, state, next billing date |

All three need a bearer token from `POST /api/authenticate`. The shopper is always the token's user.

### Configuration

| Key | Meaning |
|---|---|
| `Maxio:ApiKey` | API key (secret) |
| `Maxio:Subdomain` | Site subdomain; the API address is `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Used as the API base address instead, for example for an EU-hosted site |

For local development, store them in user secrets (PowerShell, from the repository root):

```powershell
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

`dotnet user-secrets set` prints the value it stored, so don't run it where output is logged. User
secrets are only read in the `Development` environment; elsewhere supply `Maxio__ApiKey` and so on
from a secret store. Without this configuration the rest of the API works and these three endpoints
return `503`.

### Behaviour worth knowing

- **Customer link:** the Maxio customer's `reference` is the lower-cased eShop user name. It survives
  restarts and database resets, but renaming a user would detach their subscriptions.
- **Payment:** no card is collected, so subscriptions are created with invoice (`remittance`)
  collection. Plans that require a payment method are listed but refused with `422`.
- **Duplicates:** prevented by a per-user lock, a check for an ongoing subscription to the same plan,
  and Maxio's `uniqueness_token` across application instances. A user may hold different plans at once.
- **Errors:** `404` unknown plan, `409` identical request still in flight, `422` Maxio refused it,
  `502`/`503`/`504` Maxio unavailable, not configured, or timed out.
- **Not included:** plan changes, cancellation, metered usage, webhooks, and a storefront UI.

### Tests

`dotnet test` covers this against a fake Maxio. To run the end-to-end test against a Maxio **test**
site (it creates throwaway customers and purges them):

```powershell
$env:MAXIO_LIVE_TESTS = "1"
dotnet test tests/PublicApiIntegrationTests --filter TestCategory=Live
```
