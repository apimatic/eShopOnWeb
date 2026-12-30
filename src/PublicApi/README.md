# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow, with Maxio Advanced Billing as the
system of record. No subscription data is stored locally: the shopper's Maxio customer is found by its `reference`
(the eShopOnWeb user name), and every write is settled against Maxio's own record, so a double click, a client retry
or a dropped connection returns the existing result instead of creating a duplicate.

| Endpoint (JWT) | What it does |
| --- | --- |
| `GET /api/subscription-plans` | Plans offered: the live products of the product family `Maxio:ProductFamilyHandle` (`isComplete` = false if only part of the list could be read). |
| `POST /api/subscriptions` `{"planHandle":"eshop-pro"}` | Ensures the Maxio customer, then subscribes. `201` when created, `200` when the shopper already holds that plan. |
| `GET /api/my-subscriptions` | The caller's subscriptions (plan, price, state, next billing date), newest first. |
| `POST /api/subscriptions/{id}/switch` `{"planHandle":"basic-plan"}` | Moves the subscription to another plan (prorated). |
| `POST /api/subscriptions/{id}/cancel` | Cancels immediately. |

Errors come back as `{"StatusCode":…, "Message":…}`: 400 unknown plan, 401 no/unknown user, 404 not your
subscription, 409 switch of an inactive subscription, 422 refused by Maxio (with its reason), 502/503/504 when Maxio
is unavailable, throttling or slow (retrying the same request is safe).

Subscriptions are created with invoice-style collection (`remittance` on Relationship Invoicing sites, `invoice` on
statement sites, read from the site): this shop captures no card details, so Maxio invoices the shopper.

### Configuration (`Maxio:` section — never commit values)

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Maxio API key |
| `Maxio:Subdomain` | yes (unless `BaseUrl`) | site subdomain; base URL is derived from it |
| `Maxio:ProductFamilyHandle` | yes | product family whose products are the plans |
| `Maxio:BaseUrl` | no | used verbatim as the API base address instead of the derived one |
| `Maxio:Environment` | no | `US` (default) or `EU` |

The host refuses to start if a required key is missing or blank. In development, use user-secrets:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

The variables `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY` and `MAXIO_ENVIRONMENT` are
also read directly as a lowest-precedence fallback, and `Maxio__<Key>` environment variables work as usual.

The SDK is referenced as source from the `maxio` Claude Code plugin (it is not on NuGet) and needs the .NET 10 SDK to
build. On a machine where the plugin lives elsewhere, build with
`-p:MaxioSdkProject=<path>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`.
