# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions (Maxio Advanced Billing)

Recurring billing runs alongside the basket/order flow. Maxio is the system of record.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans (products) of the configured product family |
| `POST /api/subscriptions` with `{ "productHandle": "..." }` | Subscribe the signed-in user: `201` when created, `200` with `alreadySubscribed: true` when a live subscription to that plan exists |
| `GET /api/my-subscriptions` | The signed-in user's subscriptions, newest first |

All three need a JWT from `POST /api/authenticate`.

### Configuration

PublicApi does not start without these settings. Use user-secrets or `Maxio__*` environment variables; never put values in the repository.

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key of the Maxio site |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site subdomain (US region host) |
| `Maxio:ProductFamilyHandle` | yes | Family whose products are offered as plans |
| `Maxio:BaseUrl` | no | API base address, used as given (other regions, proxies, mocks) |

The Maxio SDK is referenced as a project from the `maxio-advanced-billing` plugin directory (see `PublicApi.csproj`), so the build, including the Dockerfile, needs the plugin at that relative path.

### Behaviour worth knowing

- The Maxio customer reference is the lower-cased eShop user name, so it survives database re-seeds.
- A per-user row in `SubscriptionClaims` serialises writes, so a double-click creates one customer and one subscription.
- Subscriptions use `remittance` collection because no card is captured.
- A create whose answer is lost is looked up by reference. If it cannot be confirmed, the API answers `503` and will not send another create for one minute.
