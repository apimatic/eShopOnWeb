# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow, with Maxio Advanced
Billing as the system of record. All three endpoints require a JWT from `POST /api/authenticate`.

| Endpoint | What it does |
| --- | --- |
| `GET /api/subscription-plans` | Products of the configured Maxio product family: handle, name, price, interval. `truncated` is `true` if the listing was cut short. |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Makes sure the caller has a Maxio customer, then subscribes them to the plan. Idempotent per (user, plan): returns `201` when this call created the subscription and `200` with the same subscription on any repeat. It never returns `409`. Shoppers pay by invoice (remittance or invoice collection, whichever the site allows), so plans that require a card answer `422`. |
| `GET /api/my-subscriptions` | The caller's subscriptions with plan, price, state, `nextBillingAt`, `currentPeriodEndsAt` and balance. It never creates a customer. |

### Configuration

The settings bind from the `Maxio:` section. The host **refuses to start** if a required key is missing.

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Maxio API key. Keep it in user-secrets or a secret store, never in a file in this repo. |
| `Maxio:Subdomain` | yes, unless `Maxio:BaseUrl` is set | Maxio site subdomain. |
| `Maxio:ProductFamilyHandle` | yes | The family whose products are offered as plans. |
| `Maxio:BaseUrl` | no | When set, it is used verbatim as the API base address. |

For local development, load the values into user-secrets from the environment:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

`MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_DEFAULT_PRODUCT_FAMILY` are also read directly, as the
lowest-priority source. Other deployments can set `Maxio__ApiKey` and the other keys the same way.

The Maxio .NET SDK is referenced as source from the `maxio` Claude Code plugin. If the plugin is installed
somewhere else, build with `-p:MaxioSdkProject=<path to MaxioAdvancedBilling.csproj>`.
