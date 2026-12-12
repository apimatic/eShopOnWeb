# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring plans run alongside the one-time Catalog → Basket → Order flow. Maxio is the billing system of record.

| Endpoint | Auth | What it does |
| --- | --- | --- |
| `GET /api/subscription-plans` | JWT | Plans (products) of the configured Maxio product family; `isPartial` is true if the listing hit its page cap. |
| `POST /api/subscriptions` `{"planHandle":"..."}` | JWT | Subscribes the caller (identity from the token). `201` created, `200` already subscribed, `202` pending confirmation, `400` unknown plan, `409` already on another plan, `422` Maxio rejected it, `502`/`503` billing unavailable. |
| `GET /api/my-subscriptions` | JWT | The caller's subscriptions read live from Maxio: plan, price, state, next billing date. |

Subscribing is idempotent per shopper: a claim row (`SubscriptionEnrollments`, primary key = user name) is inserted before any Maxio
write, so a double-click never creates a second Maxio customer or subscription. The customer carries the user name as its
Maxio `reference`; the subscription carries an app-generated reference so an ambiguous create (timeout, dropped
connection, 5xx) is settled by looking it up instead of being reported as failed. Subscriptions are created
invoice-collected (`remittance`/`invoice`, per the site's architecture) because the storefront captures no card.

### Configuration

Bound from the `Maxio` section; the host refuses to start when a required value is missing. Never put values in
`appsettings*.json`.

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Site API key (secret). |
| `Maxio:Subdomain` | yes, unless `Maxio:BaseUrl` is set | Site subdomain → `https://{subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | yes | Handle of the product family whose products are the plans. |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address instead of the subdomain-derived one (EU site, proxy, stub). |

Development (values come from the `MAXIO_*` environment variables, so nothing is typed into a file):

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

Elsewhere use environment variables (`Maxio__ApiKey`, …) or a secret store. User-secrets load only when
`ASPNETCORE_ENVIRONMENT=Development`. A rotated API key takes effect on the next restart.

The Maxio .NET SDK is not on NuGet: `src/Infrastructure` references it as source from the `maxio` Claude Code plugin
(`MaxioSdkProject` MSBuild property; override with `-p:MaxioSdkProject=<path to MaxioAdvancedBilling.csproj>`).
The Docker images do not include it.
