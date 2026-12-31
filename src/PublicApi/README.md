# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions sit beside the one-time Catalog → Basket → Order flow. Maxio is the system of record; nothing about subscriptions is stored in the shop's databases.

| Endpoint | Purpose |
|----------|---------|
| `GET /api/subscription-plans` | Plans (products) in the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe the signed-in shopper. `201` when created, `200` with `alreadySubscribed: true` when they already hold the plan |
| `GET /api/my-subscriptions` | The signed-in shopper's subscriptions, including ended ones |

All three need a bearer token from `POST /api/authenticate`.

### Configuration

Keep the API key out of the repository: use user-secrets (Development) or environment variables such as `Maxio__ApiKey`.

```
dotnet user-secrets set "Maxio:ApiKey" "<api key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<site subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<product family handle>" --project src/PublicApi
```

| Key | Required | Notes |
|-----|----------|-------|
| `Maxio:ApiKey` | yes | |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Requests go to `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | yes | |
| `Maxio:BaseUrl` | no | Used as the API base address instead of the subdomain |
| `Maxio:PaymentCollectionMethod` | no | `remittance` (default): Maxio invoices the customer |
| `Maxio:TimeoutSeconds` | no | Default 30 |

The application starts without these settings; only the subscription endpoints answer `503`.

### Behaviour worth knowing

* The shopper's user name is the Maxio customer `reference`. Subscriptions get the reference `{userName}:{planHandle}:{n}`. Maxio keeps both unique, so repeated or concurrent requests cannot create duplicates, even across application instances.
* A shopper can hold one live subscription per plan, and can hold different plans side by side. Changing or cancelling a plan is not part of this API.
* No card is captured, so signups are invoiced and the subscription shows an outstanding balance. Plans marked "payment method required" in Maxio are refused with `422`.
