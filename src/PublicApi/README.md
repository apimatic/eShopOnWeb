# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

| Endpoint | Purpose |
|---|---|
| `GET /api/subscription-plans` | Plans in the configured Maxio product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe the caller. `201` when created, `200` with the existing subscription when already subscribed |
| `GET /api/my-subscriptions` | The caller's subscriptions, current ones first |

All three need a bearer token from `POST /api/authenticate`.

Settings come from the `Maxio` configuration section:

| Key | Notes |
|---|---|
| `Maxio:ApiKey` | Secret. Never put it in `appsettings*.json` |
| `Maxio:Subdomain` | The site's bare subdomain. Used to build `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | The product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Used as is instead of the derived address, e.g. `https://{subdomain}.ebilling.maxio.com` for an EU-hosted site |

For local development, load them into user-secrets from the `MAXIO_*` environment variables (PowerShell, from the repository root):

```powershell
@{ 'Maxio:ApiKey' = $env:MAXIO_API_KEY; 'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN; 'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY } |
    ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

How it behaves:

- Maxio is the system of record and nothing is stored locally. Users are matched to Maxio customers by a `reference` derived from the user name.
- Maxio rejects duplicate references, which is what stops a double-click or a retry from creating a second customer or subscription.
- A user can hold one current subscription per plan, and can hold different plans at the same time.
- Subscriptions use `remittance` collection: Maxio invoices the customer. Plans that require a payment method are listed with `requiresPaymentMethod: true` but can't be subscribed to, because this app doesn't collect cards.
