# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring plans, alongside the one-time basket and order flow. Maxio is the system of record.
All three endpoints need a bearer token from `POST /api/authenticate`; the subscriber is always the token's user.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans (products) in the configured product family |
| `POST /api/subscriptions` with `{"planHandle":"..."}` | Subscribe. `201` when created, `200` with `alreadySubscribed` when the user already holds the plan |
| `GET /api/my-subscriptions` | The user's subscriptions, read from Maxio |

Errors: `400` plan not offered, `409` the same request is still in progress, `422` Maxio refused it,
`502` Maxio unavailable, `503` sent but not confirmed (check `my-subscriptions`), `504` Maxio too slow.

### Configuration

The host does not start without it. Keep values out of the repository (user-secrets, environment variables as `Maxio__ApiKey`, or a vault).

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | secret |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Maxio site |
| `Maxio:ProductFamilyHandle` | yes | family whose products are offered |
| `Maxio:BaseUrl` | no | used verbatim as the API base address |
| `Maxio:Environment` | no | `US` (default) or `EU` |

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
```

### Things to know

* The Maxio SDK is a project reference to the `maxio-advanced-billing` plugin directory next to the repository
  (`../marketplace/plugins/...`). `PublicApi` only builds where the plugin is installed there, including in Docker and CI.
* The Maxio customer reference is the lower-cased user name. No card is captured: subscriptions are billed by invoice (`remittance`).
* Duplicate requests are refused by a primary key on `SubscriptionClaims`. With SQL Server, apply the
  `AddSubscriptionClaims` migration (the Web app applies catalog migrations at startup).
