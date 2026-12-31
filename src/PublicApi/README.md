# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio)

Recurring plans, billed by Maxio Advanced Billing. This sits beside the basket/order flow and does not change it.

| Endpoint | Purpose |
|---|---|
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe the caller. `201` when created, `200` with `alreadySubscribed: true` when already held |
| `GET /api/my-subscriptions` | The caller's subscriptions, newest first |

All three need a bearer token from `POST /api/authenticate`. The subscriber is taken from the token only.

Errors: `400` missing or malformed input, `401` no valid token, `404` unknown plan, `422` refused by billing
(for example a plan that requires a card), `503` billing unreachable, rate limited or not configured.

### Configuration

| Key | Notes |
|---|---|
| `Maxio:ApiKey` | Secret |
| `Maxio:Subdomain` | Site subdomain |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Used verbatim as the API base address. Needed for EU-hosted sites, since the derived address is the US one |

For local development keep them in user-secrets, from the repository root:

```powershell
dotnet user-secrets set "Maxio:ApiKey" "$env:MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$env:MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$env:MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

User-secrets are only read in the `Development` environment. Elsewhere use environment variables
(`Maxio__ApiKey` and so on) or a secret store. Without these settings the rest of the API still runs.

### How it behaves

- **Maxio is the system of record.** Nothing is stored locally, so a restart loses nothing.
- **Identity.** The Maxio customer `reference` is the lower-cased user name. Subscription references are
  `{user}:{plan}:{n}`, where `n` goes up each time the user subscribes again after a subscription has ended.
- **No duplicates.** Maxio refuses a reference it already holds, which protects across instances. A per-user
  lock handles the ordinary double-click within one instance. A user holds at most one live subscription per
  plan, but may hold several different plans.
- **Failed writes are not retried blindly.** After a timeout or server error the record is looked up by reference.
- **No card capture.** Subscriptions use invoice collection (`remittance`, or `invoice` on legacy sites), so
  plans that require a payment method are listed but cannot be subscribed to here.
- **Not covered:** cancelling, changing plan, metered usage and webhooks.
