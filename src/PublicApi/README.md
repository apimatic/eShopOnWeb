# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio)

Recurring subscriptions run alongside the one-time basket/checkout flow, with [Maxio Advanced Billing](https://www.maxio.com/) as the system of record. Nothing is stored in the eShopOnWeb databases. The client in `Infrastructure/Billing/Maxio` follows the OpenAPI specification in `maxio-spec/`.

All endpoints need a bearer token from `POST /api/authenticate`; the caller is always the user named in the token.

| Endpoint | Result |
|---|---|
| `GET /api/subscription-plans` | The products of the configured product family |
| `POST /api/subscriptions` with `{"planHandle": "..."}` | `201` with the new subscription, or `200` with the existing one if the user is already subscribed to that plan |
| `GET /api/my-subscriptions` | The user's subscriptions, newest first, including ended ones |

Errors: `400` missing or unreadable `planHandle`, `401` no valid token, `404` unknown plan, `422` refused (e.g. the plan requires a payment method), `503` Maxio is unreachable or misconfigured (see the log for the cause).

### Configuration

| Key | Meaning |
|---|---|
| `Maxio:ApiKey` | API key of the site |
| `Maxio:Subdomain` | Site subdomain; the API address becomes `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Replaces the derived API address, e.g. for a site in Maxio's EU environment |

Keep the values out of the repository. For development, put them in user secrets (from this folder, in bash):

```
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

Elsewhere, use environment variables such as `Maxio__ApiKey`, or another configuration provider.

### Behavior worth knowing

- **No duplicates.** Customers and subscriptions are created with a `reference` derived from the user name and plan, and Maxio refuses a second record with the same reference. Double-clicks, retries, lost responses and multiple servers therefore all end up with one subscription.
- **One subscription per plan, not per user.** Subscribing to a second plan adds a subscription; it does not switch plans. After a cancellation the same plan can be subscribed to again.
- **No card capture.** Subscriptions use the `remittance` collection method, so Maxio invoices the customer. Plans that require a payment method are listed with `requiresPaymentMethod: true` and refused on subscribe.
