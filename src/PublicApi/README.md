# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring plans sit beside the one-time catalog/basket/order flow. Maxio is the system of record.
All three routes need a bearer token from `POST /api/authenticate`.

| Route | Result |
| --- | --- |
| `GET /api/subscription-plans` | The products of the configured product family. |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | `201` for a new subscription, `200` when the caller already holds the plan. |
| `GET /api/my-subscriptions` | The caller's subscriptions with plan, price, state and next billing date. |

Errors: `400` unknown or missing plan, `409` the same request is still running, `422` Maxio rejected it,
`502` Maxio unavailable, `503` a write was not confirmed (check `my-subscriptions` before retrying).

### Configuration

The host does not start without these.

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key (secret). |
| `Maxio:Subdomain` | Site subdomain. |
| `Maxio:ProductFamilyHandle` | Product family whose products are the plans. |
| `Maxio:BaseUrl` | Optional. Used as given as the API address. Needed for EU sites. |

```powershell
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

User-secrets load only in the `Development` environment. Elsewhere use `Maxio__ApiKey` and so on.

### Behaviour worth knowing

- No card is captured, so subscriptions are created with Maxio's invoice (`remittance`) collection method.
- A user can hold one live subscription per plan. Subscribing to a second plan adds a subscription; there is no
  plan change or cancel endpoint.
- The Maxio customer is found by the reference `eshop-user:{user name}`.
- The `SubscriptionClaims` table (catalog database, migration `AddSubscriptionClaims`) stops two requests from
  creating the same customer or subscription.

### Build dependency

The Maxio .NET SDK is referenced as source from the `maxio-advanced-billing` plugin directory, outside this
repository (see the `ProjectReference` in `PublicApi.csproj`). CI, Docker (`docker-compose`, the `Dockerfile`)
and other machines cannot build this project unless the SDK is available at that path, or the reference is
pointed at their copy. Building it needs the .NET 10 SDK.
