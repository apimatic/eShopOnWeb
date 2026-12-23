# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio)

Recurring subscriptions, billed by Maxio Advanced Billing. This is separate from the
Catalog / Basket / Order flow. All three endpoints need a bearer token from `POST /api/authenticate`.

| Endpoint | Purpose |
|----------|---------|
| `GET /api/subscription-plans` | Products of the configured product family |
| `POST /api/subscriptions` | Body `{"planHandle": "..."}`. `201` when created, `200` when the caller already holds the plan |
| `GET /api/my-subscriptions` | The caller's subscriptions with state, price and next billing date |

### Configuration

| Key | Required | Meaning |
|-----|----------|---------|
| `Maxio:ApiKey` | yes | API key (secret) |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site subdomain, giving `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are offered |
| `Maxio:BaseUrl` | no | Used as the API base address instead of the derived one (needed for EU-hosted sites) |
| `Maxio:PaymentCollectionMethod` | no | Default `remittance` (invoiced, no card). Use `invoice` on legacy statement-based sites |

For local development, keep them in user secrets (loaded in the `Development` environment):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

`user-secrets set` prints the value it saved, so mind shared terminals and CI logs.
Elsewhere, use environment variables such as `Maxio__ApiKey`. Without these settings the rest of
the API still works and the subscription endpoints answer `503`.

### Behaviour

- Maxio is the only store; nothing about subscriptions is saved locally.
- The Maxio customer `reference` is the lower-cased eShopOnWeb user name. Names are derived from
  the email address, since eShopOnWeb does not collect them.
- Subscribing is idempotent per user and plan. A canceled or expired subscription does not block a new one.
- Errors: `404` unknown plan, `422` refused by Maxio, `502` Maxio unreachable or failing,
  `503` rate limited or not configured.

### Not covered

Cancel, plan change, card capture, webhooks and metered usage.
