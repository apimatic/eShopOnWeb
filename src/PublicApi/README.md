# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring plans, alongside the one-time Basket/Order flow. Maxio is the system of record: nothing is stored locally. The contract used is the OpenAPI specification in `/maxio-spec`.

All three endpoints need a bearer token from `POST /api/authenticate`; the caller is taken from the token.

| Endpoint | Result |
| --- | --- |
| `GET /api/subscription-plans` | Unarchived plans of the configured product family, cheapest first |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | `201` for a new subscription, `200` with `alreadySubscribed: true` when the user already holds the plan |
| `GET /api/my-subscriptions` | The user's subscriptions with plan, price, state and next billing date |

### Configuration

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key (secret) |
| `Maxio:Subdomain` | Site subdomain; the API address is `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Used as-is as the API address instead (for example an EU site, `https://{subdomain}.ebilling.maxio.com`) |

Keep the values out of the repository. For development use user-secrets (run from the repository root):

```
dotnet user-secrets --project src/PublicApi set "Maxio:ApiKey" "<key>"
dotnet user-secrets --project src/PublicApi set "Maxio:Subdomain" "<subdomain>"
dotnet user-secrets --project src/PublicApi set "Maxio:ProductFamilyHandle" "<family handle>"
```

Elsewhere, use environment variables (`Maxio__ApiKey` and so on). Without these settings the rest of the API still runs; the subscription endpoints answer `503`.

### Behaviour

- **One customer per user.** The Maxio customer `reference` is the lower-cased eShopOnWeb user name.
- **One live subscription per user and plan.** Concurrent requests are serialized in-process. Across instances, a deterministic subscription `reference` makes Maxio reject the duplicate. A `canceled`, `expired`, `trial_ended` or `failed_to_create` subscription can be replaced; other states (including `past_due` and `on_hold`) are returned as they are.
- **No card capture.** Plans that do not require a payment method are billed by invoice (`remittance`, or `invoice` on legacy Statements sites). Plans that require one are refused by Maxio, reported as `422`.
- **Errors.** `404` unknown plan, `422` refused by Maxio, `502` unexpected Maxio response, `503` Maxio unavailable or not configured. Throttled calls and failed reads are retried; failed writes are not.

### Limits

Changing plan, cancelling, card capture, webhooks and the metered `api-call` component are not implemented. Subscribing to a second plan adds a second subscription.

### Tests

`dotnet test` uses an in-memory fake of Maxio. To also run the end-to-end test against the configured sandbox (it creates a throwaway user and purges it), set `MAXIO_LIVE_TESTS=1`. If your shell sets `ASPNETCORE_URLS` to an https address, unset it first: the test host would redirect and drop the bearer token.
