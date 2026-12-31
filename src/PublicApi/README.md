# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions sit alongside the one-time Catalog → Basket → Order flow and do not change it. Maxio is the system of record: nothing about subscriptions is stored in the eShopOnWeb databases. The API contract used is the OpenAPI specification in `maxio-spec/`.

### Endpoints

All three require a bearer token from `POST /api/authenticate`; the shopper is taken from the token.

| Endpoint | Result |
| --- | --- |
| `GET /api/subscription-plans` | The products of the configured product family, cheapest first |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | `201` for a new subscription, `200` with `alreadySubscribed: true` if the shopper already has that plan |
| `GET /api/my-subscriptions` | The shopper's subscriptions, newest first |

Errors: `400` missing or unreadable request, `401` no valid token, `404` unknown plan, `422` Maxio refused the signup (the message says why), `502` Maxio failed or was unreachable (safe to retry), `503` billing not configured or credentials refused.

### Configuration

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key (secret) |
| `Maxio:Subdomain` | Site subdomain; the server is `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Product family whose products are the plans |
| `Maxio:BaseUrl` | Optional. Used as the API base address instead of the derived one, e.g. `https://{subdomain}.ebilling.maxio.com` for an EU-hosted site |

For local development keep them in user secrets, never in `appsettings*.json`:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

(User secrets are only read in the `Development` environment; elsewhere use environment variables such as `Maxio__ApiKey`.)

### Behaviour

- **Identity.** The Maxio customer `reference` is the lower-cased user name, the same key eShopOnWeb uses for baskets and orders. It survives restarts of the in-memory database. If an application lets users change or recycle user names, switch to an immutable id.
- **One live subscription per plan.** Canceled, expired, failed and trial-ended subscriptions do not count. Double-clicks and concurrent requests create one customer and one subscription, also across several API instances, because Maxio rejects a repeated customer or subscription `reference`.
- **No card capture.** Plans that do not require a payment method are billed by invoice (`remittance`, or `invoice` on legacy sites). Plans that do require one are listed with `requiresPaymentMethod: true` and Maxio refuses them with `422`.

### Tests

`dotnet test` needs no Maxio account. To also run the end-to-end test against a Maxio **test** site (it registers a throwaway shopper and purges what it creates), use the settings above and set `MAXIO_LIVE_TESTS=1`.

If `ASPNETCORE_URLS` in your shell names an https port, unset it before running the tests: the older endpoint tests otherwise follow an https redirect that drops the token.
