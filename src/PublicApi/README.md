# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans on offer: the products of the configured Maxio product family |
| `POST /api/subscriptions` with `{"planHandle":"..."}` | Subscribe the caller. `201` when created, `200` with the existing subscription if already subscribed |
| `GET /api/my-subscriptions` | The caller's subscriptions, including ended ones |

All three need a bearer token from `POST /api/authenticate`.

### Configuration

| Key | |
| --- | --- |
| `Maxio:ApiKey` | Required. A secret: keep it in user-secrets or the environment, never in `appsettings*.json` |
| `Maxio:ProductFamilyHandle` | Required |
| `Maxio:Subdomain` | Required unless `Maxio:BaseUrl` is set |
| `Maxio:BaseUrl` | Optional. Used as is instead of `https://{Subdomain}.chargify.com`, e.g. for EU-hosted sites |

For local development, from this folder:

```
dotnet user-secrets set "Maxio:ApiKey" "<api key>"
dotnet user-secrets set "Maxio:Subdomain" "<subdomain>"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<family handle>"
```

Elsewhere, use environment variables such as `Maxio__ApiKey`. Without these settings the subscription endpoints answer `503` and the rest of the API works as usual.

### How it behaves

- Maxio is the system of record; nothing is stored in the eShopOnWeb databases. Customers and subscriptions are found through a `reference` derived from the user name and plan. Maxio enforces that references are unique, which is what makes signup idempotent across double-clicks, retries, restarts and app instances.
- A user can hold one subscription per plan. A plan can be subscribed to again once the previous subscription has ended.
- No card is captured, so subscriptions are billed by invoice (`remittance`). They become active immediately, with the first period showing as `outstandingBalance`. Plans that need a payment method are listed with `requiresPaymentMethod: true` and refused with `422`.
- Plans are cached for one minute.
