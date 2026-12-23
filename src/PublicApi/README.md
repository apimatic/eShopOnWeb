# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run in parallel to the one-time Basket/Order flow, with Maxio as the system of record: nothing about a subscription is stored in the local databases. All three endpoints need a bearer token from `POST /api/authenticate`; the shopper is always the user named by the token.

| Endpoint | Purpose |
|---|---|
| `GET /api/subscription-plans` | Products of the configured product family that have an API handle |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe. `201` when created, `200` with the existing subscription when the shopper already holds the plan |
| `GET /api/my-subscriptions` | All of the shopper's subscriptions, including ended ones, newest first |

Failures: `400` malformed request, `401` no valid token, `404` unknown plan, `422` Maxio refused (its reasons are in `message`), `502` Maxio misbehaved or refused our credentials, `503` Maxio is unavailable or not configured (safe to retry).

### Configuration

| Key | Value |
|---|---|
| `Maxio:ApiKey` | API key of the site (secret) |
| `Maxio:Subdomain` | Subdomain of the site; the API address becomes `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Handle of the product family that holds the plans |
| `Maxio:BaseUrl` | Optional. Used instead of the derived address, e.g. `https://{subdomain}.ebilling.maxio.com` for a site hosted in the EU |

Never put the values in this repository. For development use user-secrets, for example from environment variables (PowerShell, repository root):

```powershell
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

Elsewhere, set `Maxio__ApiKey` and so on as environment variables. The settings are validated on first use, so the rest of the API works without them.

### Behavior worth knowing

- **No duplicates.** Maxio customers and subscriptions are created with a `reference` derived from the user name, and from the customer, plan and a sequence number respectively. Maxio enforces that references are unique, so concurrent requests, even to different instances, end up with one customer and one subscription. Failed writes are never replayed automatically, but callers can safely retry.
- **One subscription per plan.** A shopper can hold different plans at the same time, and can subscribe to a plan again once the previous subscription has ended.
- **No card capture.** Subscriptions are created with `remittance` collection, i.e. billed by invoice; Maxio rejects its default, `automatic`, when there is an amount due and no payment method on file. Plans that require a payment method (`requiresPaymentMethod`) are left to Maxio, which answers `422`.
- The implementation is in `src/Infrastructure/Maxio`, behind `ISubscriptionService` in `ApplicationCore`.
