# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Recurring subscriptions are billed by [Maxio Advanced Billing](https://www.maxio.com), which is the system of record: this application stores no subscription data of its own. All endpoints need a bearer token from `POST /api/authenticate`; the caller is always the user in the token.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Lists the plans in the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribes the caller. `201` when created, `200` with the existing subscription when they already have the plan |
| `GET /api/my-subscriptions` | Lists the caller's subscriptions, ended ones included |

Failures: `400` invalid request, `404` unknown plan, `422` refused by Maxio or the plan needs a payment method, `503` Maxio unreachable, throttling or misconfigured.

### Configuration

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key. Secret |
| `Maxio:Subdomain` | Site subdomain. The API address becomes `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Used verbatim as the API base address instead of the derived one, e.g. for EU-hosted sites |

In development keep them in user-secrets, for example `dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi`. User-secrets load only in the `Development` environment; elsewhere use environment variables such as `Maxio__ApiKey`. Without these settings the rest of the API works and the billing endpoints return `503`.

### Design notes

- **Idempotency.** Customers and subscriptions are created under references derived from the user name and plan handle (see `BillingReference`). Maxio enforces that references are unique, so of several simultaneous requests one succeeds and the others return its result, across app instances and restarts. Changing how references are derived would orphan existing customers.
- **One current subscription per plan.** Different plans can be held side by side, and a plan can be subscribed to again once the earlier subscription has ended.
- **Payment.** No card is captured. Subscriptions are created for invoicing (`remittance`), so an unpaid balance is collected through Maxio. Plans marked as requiring a card are listed with `requiresPaymentMethod: true` and refused.
