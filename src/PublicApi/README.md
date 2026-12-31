# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription endpoints

Recurring billing, with [Maxio Advanced Billing](https://developers.maxio.com) as the system of record. All endpoints need a bearer token from `POST /api/authenticate`; the shopper is the user in the token.

| Endpoint | Result |
| --- | --- |
| `GET /api/subscription-plans` | The plans in the configured product family. |
| `POST /api/subscriptions` with `{"planHandle": "..."}` | `201` with the new subscription, or `200` with the existing one if the shopper already has a current subscription to that plan. |
| `GET /api/my-subscriptions` | The shopper's subscriptions; current ones first, then ended ones. |

Errors: `400` no plan handle, `401` no valid token, `404` unknown plan, `422` refused (e.g. the plan requires a payment method), `503` Maxio unavailable or not configured (the reason is logged).

### Configuration

| Key | |
| --- | --- |
| `Maxio:ApiKey` | Required. A secret: never put it in a file in this repository. |
| `Maxio:Subdomain` | Required unless `Maxio:BaseUrl` is set. |
| `Maxio:ProductFamilyHandle` | Required. The product family whose products are offered as plans. |
| `Maxio:BaseUrl` | Optional. Used as is instead of `https://{subdomain}.chargify.com`, e.g. `https://{subdomain}.ebilling.maxio.com` for EU sites. |

For development, load them from environment variables into user-secrets (bash):

```
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Elsewhere use environment variables (`Maxio__ApiKey`, ...) or a vault. Without configuration only these endpoints are unavailable.

### Design notes

- **No local mapping table.** Customers and subscriptions get a `reference` derived from the user name (and plan), see `BillingReferences`. Maxio rejects duplicate references, so repeated or concurrent requests, even across app instances, cannot create a second record.
- **References stay taken after cancellation**, so re-subscribing uses the next sequence number.
- **No card is captured.** Subscriptions are created for invoicing (`remittance`), and plans that require a payment method are listed but refused.
