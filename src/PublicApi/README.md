# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio)

Recurring subscriptions, with [Maxio Advanced Billing](https://www.maxio.com/) as the system of record. This runs alongside the basket/order flow and does not affect it.

| Endpoint | Purpose |
|---|---|
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` | Subscribe the caller: `{ "planHandle": "..." }`. `201` when created, `200` with the existing subscription if they already have the plan |
| `GET /api/my-subscriptions` | The caller's subscriptions, current ones first |

All three need a bearer token from `POST /api/authenticate`. Errors: `400` malformed request, `404` unknown plan, `422` plan cannot be subscribed to or was declined, `503` billing unavailable or not configured (see the log).

### Configuration

| Key | |
|---|---|
| `Maxio:ApiKey` | Required. Keep it in user-secrets or the environment (`Maxio__ApiKey`), never in `appsettings*.json` |
| `Maxio:Subdomain` | Site subdomain; the API address becomes `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Required. Handle of the product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Used as-is as the API base address instead of the subdomain, e.g. for an EU-hosted site (`https://{subdomain}.ebilling.maxio.com`) |

Loading them from the `MAXIO_*` environment variables (PowerShell, repository root):

```powershell
$p = "src/PublicApi/PublicApi.csproj"
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project $p
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project $p
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project $p
```

User-secrets are only read when `ASPNETCORE_ENVIRONMENT` is `Development`.

### Design notes

- **Nothing is stored locally.** The lower-cased username is the Maxio customer `reference`, so the link survives restarts and database resets. Renaming an account therefore needs the customer's reference updated in Maxio.
- **Duplicates are prevented by Maxio, not by us.** Each subscription is created with a `reference` derived from the shopper, the plan and the subscription it replaces. Maxio rejects a second use, so concurrent requests on any number of servers create one subscription and the rest return it.
- **Billing is by invoice** (`remittance`), because there is no card capture. Plans that require a payment method are listed with `requiresPaymentMethod: true` and refused with `422`.
- A shopper may hold different plans at once. Changing plan and cancelling are not exposed; do those in Maxio.
