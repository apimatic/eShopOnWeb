# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time basket and order flow. Maxio is the system of
record; the application stores no customers or subscriptions of its own. All endpoints need a bearer
token from `POST /api/authenticate`, and the shopper is identified by that token.

| Endpoint | Purpose |
|----------|---------|
| `GET /api/subscription-plans` | The products of the configured product family. |
| `POST /api/subscriptions` | Body `{ "planHandle": "..." }`. `201` for a new subscription, `200` with `alreadySubscribed: true` if the shopper already holds the plan. |
| `GET /api/my-subscriptions` | The shopper's subscriptions, including ended ones, newest first. |

### Settings

| Key | Meaning |
|-----|---------|
| `Maxio:ApiKey` | API key (secret). |
| `Maxio:Subdomain` | Site subdomain; requests go to `https://{subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered as plans. |
| `Maxio:BaseUrl` | Optional. Used as the API base address instead of the one derived from the subdomain. Set it for an EU-hosted site (`https://{subdomain}.ebilling.maxio.com`). |

Keep the values out of the repository. For local development use user-secrets (PowerShell shown):

```powershell
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

`dotnet user-secrets set` prints the value it saves, so clear your terminal afterwards. Elsewhere,
supply the same keys as environment variables (`Maxio__ApiKey` and so on). Without them the rest of
the API still runs and the subscription endpoints answer `503`.

### Behaviour worth knowing

- **Customer link.** The Maxio customer `reference` is the eShop user name, lower-cased.
- **No duplicates.** A shopper holds at most one live subscription per plan. Requests are serialised per
  user, an existing live subscription is returned as is, and each new one gets a predictable
  `reference` (`user:plan`, then `user:plan:2` after a cancellation), which Maxio refuses to accept
  twice. Maxio does not document that last rule; it was observed on a sandbox site.
- **No card capture.** Subscriptions are billed by invoice (`remittance`, or `invoice` on sites without
  relationship invoicing). Plans that require a payment method are refused with `422`.
- **Errors.** `404` unknown plan, `422` refused by billing, `409` signup already in progress, `503`
  billing unreachable, throttled or misconfigured.
- **Not included.** Cancelling, changing plan, usage reporting and webhooks.
