# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

`SubscriptionEndpoints/` adds recurring subscriptions alongside the one-time Basket/Order flow. Maxio Advanced
Billing is the system of record; nothing about subscriptions is stored locally. All routes require a JWT from
`POST /api/authenticate`; the shopper is the token's user, never a value from the request.

| Route | Body | Result |
| --- | --- | --- |
| `GET /api/subscription-plans` | – | Plans (products) of the configured Maxio product family |
| `POST /api/subscriptions` | `{ "planHandle": "eshop-pro" }` | `201` new subscription, `200` if the shopper already had it (idempotent) |
| `GET /api/my-subscriptions` | – | The caller's subscriptions, newest first |
| `POST /api/subscriptions/{subscriptionId}/switch` | `{ "planHandle": "basic-plan" }` | Subscription moved to the new plan immediately |
| `POST /api/subscriptions/{subscriptionId}/cancel` | – | Subscription canceled immediately (idempotent) |

Errors: `400` unknown/missing plan, `401` no/invalid token, `404` not the caller's subscription, `409` subscription
state does not allow the change, `422` Maxio refused (its messages are returned), `502` Maxio failure or
misconfiguration, `503` Maxio unreachable/slow (safe to retry; `Retry-After` is set).

### Configuration (`Maxio:` section)

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Maxio API key. Keep it in user-secrets / environment / a secret store — never in a file in this repo. |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site subdomain; the API address becomes `https://{subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are offered as plans. |
| `Maxio:BaseUrl` | no | When set, used verbatim as the API base address (EU sites, proxies, mocks). |
| `Maxio:PaymentCollectionMethod` | no | Default `remittance` (invoiced, no card needed). `automatic`/`prepaid`/`invoice` depending on the site's architecture. |
| `Maxio:AttemptTimeoutSeconds` / `OperationBudgetSeconds` / `ReconcileTimeoutSeconds` / `CatalogCacheSeconds` | no | 10 / 30 / 15 / 60 |

The host refuses to start when a required key is missing. For local development:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

The Maxio .NET SDK is not on NuGet; `src/Infrastructure` references it from the `maxio` Claude Code plugin.
If your plugin copy lives elsewhere, build with `-p:MaxioSdkProject=<plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`.
It requires the .NET 10 SDK to compile (`global.json` rolls forward); the apps still target and run on .NET 8.
