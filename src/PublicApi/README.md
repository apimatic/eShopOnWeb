# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions

Recurring subscriptions are billed through [Maxio Advanced Billing](https://developers.maxio.com/), the system of record: eShopOnWeb stores no subscription data itself. All endpoints need a bearer token from `POST api/authenticate`.

| Endpoint | Purpose |
| --- | --- |
| `GET api/subscription-plans` | Lists the products of the configured Maxio product family. |
| `POST api/subscriptions` | Subscribes the caller to a plan: `{ "planHandle": "..." }`. Returns `201` for a new subscription, or `200` with the existing one if the caller already has a subscription to that plan. |
| `GET api/my-subscriptions` | Lists the caller's subscriptions, newest first, including ended ones. |

Errors: `400` malformed request, `401` missing or invalid token, `404` unknown plan, `422` refused by the billing system, `503` billing unavailable or not configured (details are in the log).

### Configuration

| Key | |
| --- | --- |
| `Maxio:ApiKey` | Required. A secret; keep it out of `appsettings*.json`. |
| `Maxio:Subdomain` | Required unless `Maxio:BaseUrl` is set. The API is called at `https://{subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | Required. The product family whose products are offered as plans. |
| `Maxio:BaseUrl` | Optional. Used as the API base address as is, e.g. for sites in Maxio's EU environment. |

For development, set them as user secrets (or as environment variables, e.g. `Maxio__ApiKey`):

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<handle>" --project src/PublicApi
```

### How it works

- A shopper maps to the Maxio customer with reference `eshop:{user name}`, and a subscription gets the reference `eshop:{user name}:{plan handle}`, with `:2`, `:3`... appended when re-subscribing after an earlier one ended. Maxio accepts each reference only once, which is what makes subscribing idempotent, even across instances.
- Subscriptions are billed by invoice (Maxio's `remittance` collection method), because the shop does not collect payment methods. Plans that require one are listed with `requiresPaymentMethod: true` and cannot be subscribed to here.
