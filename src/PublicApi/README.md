# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

| Endpoint | Result |
|---|---|
| `GET /api/subscription-plans` | The products of the configured Maxio product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | `201` with the new subscription, or `200` with the existing one if the caller is already on the plan |
| `GET /api/my-subscriptions` | The caller's subscriptions, past and present |

All three need a bearer token from `POST /api/authenticate`; the caller is always taken from the token.
Failures are `400` (bad request), `404` (unknown plan), `422` (refused by Maxio, with the reason) or `503` (Maxio unavailable or not configured; details are logged).

### Configuration

| Key | Notes |
|---|---|
| `Maxio:ApiKey` | Secret; never put it in a file in this repository |
| `Maxio:Subdomain` | The Maxio site, giving `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | The family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional; used instead of the address derived from the subdomain, e.g. for an EU-hosted site |

For development, load them into user-secrets from the environment (PowerShell, from the repository root):

```powershell
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

User-secrets are only read in the Development environment. Elsewhere, set `Maxio__ApiKey` and so on as environment variables.

### Design notes

- **Maxio is the only system of record.** Nothing is stored locally, so there is no copy to drift and no migration. A user is linked to their Maxio customer by its `reference`, the lower-cased user name.
- **Idempotency relies on Maxio's unique references**, so it holds across app instances. Concurrent requests derive the same subscription reference (`eshop:{customerId}:{planHandle}:{n}`); Maxio accepts one and the others return the winner's subscription. `n` only advances once a subscription has ended, which allows re-subscribing.
- **A user can hold different plans at the same time.** Switching plans is not implemented.
- **Subscriptions use `remittance` collection** (Maxio invoices the customer), because the shop does not capture cards and Maxio refuses `automatic` collection of a paid plan without one.
