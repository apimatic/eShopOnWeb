# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Recurring subscriptions, separate from the basket and order flow. All three endpoints need a bearer token from `POST /api/authenticate`; the subscriber is always the token's user.

| Endpoint | Result |
|---|---|
| `GET /api/subscription-plans` | The products in the configured Maxio product family. |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | `201` with the new subscription, or `200` with the existing one if the user already has one to that plan that has not ended. |
| `GET /api/my-subscriptions` | The user's subscriptions, current ones first. |

Errors: `400` missing or malformed body, `401` no valid token, `404` unknown plan, `422` refused by billing (including plans with `requiresPaymentMethod: true`, since no card is collected), `503` Maxio unreachable or not configured.

### Configuration

| Key | |
|---|---|
| `Maxio:ApiKey` | Required. Secret: use user-secrets in development, and an environment variable (`Maxio__ApiKey`) or secret store elsewhere. |
| `Maxio:ProductFamilyHandle` | Required. The product family offered as plans. |
| `Maxio:Subdomain` | Required unless `Maxio:BaseUrl` is set. The API address becomes `https://{Subdomain}.chargify.com`. |
| `Maxio:BaseUrl` | Optional. Used verbatim as the API address, for example `https://{site}.ebilling.maxio.com` for an EU-hosted site. |

Settings are checked on first use, so without them only the subscription endpoints fail (`503`, with the reason in the log).

### How it works

- `maxio-spec/` is the contract; `src/Infrastructure/Maxio/MaxioClient.cs` implements the operations used from it.
- Maxio is the system of record and nothing is stored locally. Records are found again through their Maxio `reference`: `eshoponweb:{user name}` for customers and `eshoponweb:{user name}:{plan handle}:{n}` for subscriptions, where `n` goes up when a user subscribes again after a subscription ended.
- Maxio rejects duplicate references, which is what makes subscribing idempotent across double-clicks, retries and multiple instances.
- Subscriptions are created with `remittance` (invoice) collection, because Maxio refuses to start a priced plan with automatic collection and no card.
- A user can hold subscriptions to different plans at the same time. Switching plans and cancelling are not implemented.
