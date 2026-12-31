# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

| Endpoint | Purpose |
|---|---|
| `GET /api/subscription-plans` | Plans on offer: the products in the configured Maxio product family |
| `POST /api/subscriptions` `{"planHandle": "..."}` | Subscribe the caller. `201` when created, `200` with `alreadySubscribed: true` when they already had the plan |
| `GET /api/my-subscriptions` | The caller's subscriptions, newest first, including ended ones |

All three need a bearer token from `POST /api/authenticate`. Errors: `400` malformed request, `404` unknown plan, `422` refused by Maxio (e.g. the plan requires a payment method), `503` Maxio unreachable or misconfigured (details are in the log).

### Configuration

| Key | Meaning |
|---|---|
| `Maxio:ApiKey` | API key. Secret: use user-secrets or the environment (`Maxio__ApiKey`), never `appsettings*.json` |
| `Maxio:Subdomain` | Site subdomain; the API address becomes `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Handle of the product family that holds the plans |
| `Maxio:BaseUrl` | Optional. Used as the API address instead of the subdomain, e.g. for an EU-hosted site |

```
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

User-secrets are only read in the Development environment.

### Behaviour worth knowing

- Maxio is the only store. Its customer `reference` is the lower-cased user name, and subscription references are `{user name}/{plan handle}/{n}`. Maxio refuses duplicate references, which keeps repeated and concurrent requests from creating a second record, even across instances.
- A shopper has at most one current subscription per plan, but may hold different plans at once. After a subscription ends they can subscribe to that plan again.
- No cards are captured. Plans that don't require a payment method are created with `remittance` collection, meaning Maxio issues an invoice rather than charging a card.
