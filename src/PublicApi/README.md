# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions sit alongside the basket/checkout flow. Maxio is the system of record; nothing
is stored in the eShopOnWeb databases.

| Endpoint | Purpose |
|----------|---------|
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe the token's user. `201` when created, `200` when they already have the plan |
| `GET /api/my-subscriptions` | The token user's subscriptions, newest first |

All three need a bearer token from `POST /api/authenticate`.

### Configuration

| Key | Required | Notes |
|-----|----------|-------|
| `Maxio:ApiKey` | yes | Secret. Use user-secrets or a secret store, never `appsettings*.json` |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Resolves to `https://{subdomain}.chargify.com` (US) |
| `Maxio:ProductFamilyHandle` | yes | Its products are the plans |
| `Maxio:BaseUrl` | no | Used as the API address as is. EU sites: `https://{subdomain}.ebilling.maxio.com` |

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<family-handle>" --project src/PublicApi
```

User-secrets are only read in the `Development` environment. Elsewhere, supply the same keys through
your host's configuration (for environment variables, `Maxio__ApiKey` and so on).

### Behaviour worth knowing

- **Billing is by invoice.** No card is collected, so subscriptions are created with invoice collection
  (`remittance`, or `invoice` on legacy Statements sites). Plans that require a payment method are refused.
- **One live subscription per plan.** A shopper can hold several different plans; there is no plan change
  or cancellation endpoint.
- **No duplicates.** Customers are keyed `eshop:{username}` and subscriptions
  `eshop:{username}:{plan}:{n}`. Maxio enforces that these references are unique, which covers double
  clicks, retries after timeouts and multiple app instances.
- **Shared billing sites.** Two eShopOnWeb deployments pointed at one Maxio site would share customers
  with the same user name.
