# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Recurring subscriptions run alongside the one-time basket/order flow, with [Maxio Advanced Billing](https://www.maxio.com) as the system of record. All three endpoints need a bearer token from `POST /api/authenticate`, and the caller is always the token's user.

| Endpoint | Purpose |
|---|---|
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` with `{"planHandle": "..."}` | Subscribe. `201` when created, `200` with the existing subscription when already subscribed to that plan |
| `GET /api/my-subscriptions` | The caller's subscriptions, including ended ones |

Errors: `400` missing `planHandle`, `404` unknown plan, `422` refused (for example, the plan requires a card), `503` Maxio unavailable or not configured (details are logged only).

### Configuration

| Key | Notes |
|---|---|
| `Maxio:ApiKey` | Required. Secret |
| `Maxio:Subdomain` | Required unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | Required. Products in this family are the plans |
| `Maxio:BaseUrl` | Optional. Used as is instead of `https://{Subdomain}.chargify.com`; set it for sites in Maxio's EU environment |

Keep the values out of the repository. For local development use user-secrets (`dotnet user-secrets set "Maxio:ApiKey" "<value>" --project src/PublicApi`); elsewhere use environment variables such as `Maxio__ApiKey`. Without them the rest of the API still works, and startup logs a warning.

### Behavior worth knowing

- **Nothing is stored locally.** A shopper maps to a Maxio customer by the reference `eshopweb:{lowercase user name}`.
- **Subscribing is idempotent per user and plan.** Maxio enforces unique references, so concurrent requests on any number of servers yield one customer and one subscription. A user can hold different plans at once, and can subscribe again once a subscription has ended.
- **Subscriptions are billed by invoice** (`remittance`), because no card is captured and Maxio refuses automatic collection without one.
