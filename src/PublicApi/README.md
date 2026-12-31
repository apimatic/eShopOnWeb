# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription endpoints

Recurring plans, billed by [Maxio Advanced Billing](https://developers.maxio.com). All of them need a bearer token from `POST /api/authenticate`; the shopper is always the owner of the token.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans on offer: the products of the configured product family (cached for 30 seconds). |
| `POST /api/subscriptions` | Subscribe to a plan: `{ "planHandle": "..." }`. Returns `201` with the new subscription, or `200` with the existing one if the shopper already has that plan. |
| `GET /api/my-subscriptions` | All subscriptions of the shopper, newest first, including ended ones. |

Errors: `400` invalid body, `401` no valid token, `404` unknown plan, `422` plan requires a payment method, `502` Maxio refused the request (see the log), `503` Maxio is unavailable or not configured.

### Configuration

| Key | Value |
| --- | --- |
| `Maxio:ApiKey` | API key of the site. Secret: keep it in user secrets or a vault, never in `appsettings*.json`. |
| `Maxio:Subdomain` | Subdomain of the site; the API is called at `https://{subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | Handle of the product family to sell. |
| `Maxio:BaseUrl` | Optional. Used verbatim instead of the address derived from the subdomain, e.g. for sites hosted in the EU. |

For local development, from the root of the repository (bash):

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

User secrets are only read in the Development environment; elsewhere supply the same keys as e.g. `Maxio__ApiKey`.

### How it works

- Maxio is the only store. Customers and subscriptions carry a `reference` derived from the user name (`eshopweb-{hash}` and `eshopweb-{hash}:{plan}:{n}`), so nothing has to be kept in the shop's own databases.
- Maxio accepts each reference only once. That is what prevents duplicates for double-clicks, retries and multiple instances. `n` goes up when a shopper subscribes again after a subscription ended.
- No payment method is captured. Subscriptions are therefore invoiced (`remittance` collection) rather than charged automatically, and plans that require a payment method are listed but refused.
