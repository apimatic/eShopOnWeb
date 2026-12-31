# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time basket and order flow. Maxio is the system of record; nothing about subscriptions is stored locally.

### Configuration

| Key | Required | Purpose |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key of the site |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site subdomain (US hosting) |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | no | API base address, used as given. EU-hosted sites set `https://<subdomain>.ebilling.maxio.com` |

Keep these out of source control. From the repository root (PowerShell):

```powershell
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

User-secrets are read in the `Development` environment only. Elsewhere, use environment variables such as `Maxio__ApiKey`.
Without these settings the rest of the API works and the billing endpoints answer `503`.

### Endpoints

All require a bearer token from `POST /api/authenticate`. The shopper is always taken from the token.

| Endpoint | Result |
| --- | --- |
| `GET /api/subscription-plans` | Plans in the product family |
| `POST /api/subscriptions` with `{"planHandle": "..."}` | `201` when created, `200` with `alreadySubscribed: true` when the shopper already has that plan |
| `GET /api/my-subscriptions` | The shopper's subscriptions, newest first, including ended ones |

Errors: `400` missing `planHandle`, `404` unknown plan, `409` a request for the same plan is still in progress, `422` the plan requires a payment method or Maxio rejected the request, `502` Maxio refused the integration (credentials or site set-up), `503` Maxio is unavailable or not configured.

### Behaviour worth knowing

- **One live subscription per shopper per plan.** Different plans are independent; there is no upgrade or downgrade between them.
- **No payment capture.** Subscriptions use `remittance` collection, so Maxio issues invoices instead of charging a card. Plans that require a payment method are refused.
- **Customer mapping.** The Maxio customer reference is `eshoponweb:<lower-cased user name>`. It survives restarts, including with the in-memory database. If your deployment lets a user name be changed or reassigned, revisit this.
- **Duplicate protection.** Requests for one shopper are serialized within a process. Across processes, Maxio's unique customer and subscription references let only one create succeed. The subscription reference behaviour was verified against a sandbox site; Maxio does not document it.
- **Rate limits.** At most four Maxio calls run at once per process. With several instances, their combined concurrency counts against the site's limit.
