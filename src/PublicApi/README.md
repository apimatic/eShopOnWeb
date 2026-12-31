# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Recurring plans, alongside the one-time basket/order flow. [Maxio Advanced Billing](https://www.maxio.com) is the system of record; nothing is stored locally. All endpoints require a bearer token from `POST /api/authenticate`.

| Endpoint | Result |
|---|---|
| `GET /api/subscription-plans` | The products of the configured Maxio product family |
| `POST /api/subscriptions` with `{"planHandle": "..."}` | `201` when subscribed, `200` with the existing subscription if the caller already holds the plan |
| `GET /api/my-subscriptions` | The caller's subscriptions, including ended ones |

Errors: `400` no plan given, `404` unknown plan, `422` refused by Maxio, `503` Maxio unreachable or not configured (see the log).

### Configuration

| Key | |
|---|---|
| `Maxio:ApiKey` | Secret; never put it in `appsettings*.json` |
| `Maxio:Subdomain` | The Maxio site |
| `Maxio:ProductFamilyHandle` | The product family to offer |
| `Maxio:BaseUrl` | Optional. API base address to use instead of `https://{subdomain}.chargify.com`, e.g. for sites hosted in the EU |

For development, load them into user secrets:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Elsewhere, use environment variables (`Maxio__ApiKey`, ...).

### Behavior worth knowing

- **No duplicates.** The Maxio customer reference is `eshopweb:{user name}` and the subscription reference `{customer reference}:{plan}:{n}`. Maxio accepts each reference once, which holds across restarts and multiple instances. A failed create is resolved by looking up its reference, never by blindly repeating it.
- **One subscription per plan.** Subscribing to a second, different plan adds a subscription; it does not switch plans.
- **No card capture.** Subscriptions use Maxio's `remittance` collection: Maxio issues an invoice each period instead of charging a card.
