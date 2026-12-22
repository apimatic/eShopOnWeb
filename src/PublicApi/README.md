# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio)

The `SubscriptionEndpoints` folder adds recurring-subscription billing powered by
[Maxio Advanced Billing](https://developers.maxio.com/) (formerly Chargify). It is an
additive capability alongside the one-time Catalog → Basket → Order commerce flow:

| Endpoint | Description |
|---|---|
| `GET /api/subscription-plans` | Lists the subscription plans (Maxio products) of the configured product family. |
| `POST /api/subscriptions` | Subscribes the authenticated user to a plan (`{ "planHandle": "..." }`). Idempotent — repeating the request returns the existing subscription. |
| `GET /api/my-subscriptions` | Lists the authenticated user's subscriptions, including state and next billing date. |

All three endpoints are JWT-authenticated (same bearer token as `POST /api/authenticate`);
the caller's identity comes from the token.

### How it works

- The caller's eShopOnWeb user id is used as the Maxio customer **reference**. A Maxio
  customer is created on first subscribe (looked up first, so double-clicks and concurrent
  requests never create duplicates), and the customer is enrolled in the plan without a
  payment method (invoiced/`remittance` collection, with fallbacks for other site types).
- Every money-moving POST carries a Maxio `uniqueness_token`, and an existing live
  subscription to the requested plan short-circuits enrollment, so the flow is idempotent.
- Plan listings are cached in memory for 5 minutes.

### Configuration

Settings are bound from the `Maxio` configuration section — **never commit values**:

| Key | Environment variable | Purpose |
|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio site API key (HTTP Basic username). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; base URL defaults to `https://{Subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family whose products are offered as plans. |
| `Maxio:BaseUrl` | — | Optional; used verbatim as the API base address when set. |

In the Development environment, store the credentials with the .NET user-secrets tool
(they live outside the repository):

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "<your key>"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "<your subdomain>"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "<your family handle>"
```

Alternatively, set `Maxio__ApiKey`, `Maxio__Subdomain`, and `Maxio__ProductFamilyHandle`
environment variables (the host adds environment variables to configuration).

