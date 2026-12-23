# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions sit alongside the catalog/basket/order flow and do not change it. Maxio is the
system of record: plans, prices, subscription state and billing dates are always read from it.

| Endpoint | What it does |
| --- | --- |
| `GET api/subscription-plans` | The plans (products) of the configured product family. |
| `POST api/subscriptions` | Subscribes the caller to a plan: `{ "productHandle": "<handle from the plan list>" }`. Optional `firstName` / `lastName` are used when the caller's billing customer is first created. |
| `GET api/my-subscriptions` | The caller's subscriptions, live from Maxio. |

All three need a bearer token from `POST api/authenticate`; the caller is whoever the token names.

`POST api/subscriptions` is safe to repeat. It answers `201` (`status: "created"`), `200`
(`status: "existing"` - already subscribed to that plan, nothing created) or `202` (`status: "pending"` -
the outcome is not confirmed yet; send the same request again after `Retry-After`). A double-click, a
client retry or a restart never produces a second customer or a second subscription.

Subscriptions are created with invoice ("remittance") collection, because this API never captures a
payment method. Plans that require one are listed with `requiresPaymentMethod: true` and refused with `422`.

### Configuration

Bound from the `Maxio` section; nothing has a default and the host will not start if a value is missing.

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | The site's API key. A secret: user-secrets locally, your secret store elsewhere. |
| `Maxio:Subdomain` | The site subdomain; the API address is derived from it. |
| `Maxio:ProductFamilyHandle` | The product family whose products are the plans on offer. |
| `Maxio:BaseUrl` | Optional. When set, used verbatim as the API base address instead of the subdomain (an EU-hosted site, a proxy, a mock). |

```
dotnet user-secrets set "Maxio:ApiKey" "<api key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<site subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<product family handle>" --project src/PublicApi
```

Environment variables work as well (`Maxio__ApiKey`, ...). Never put the API key in an `appsettings` file.

### Building

`src/Infrastructure` references the Maxio Advanced Billing .NET SDK as a project, at the path where the
`maxio-advanced-billing` plugin is installed on the machine that added it. On another machine (or in CI),
install the plugin and re-point the reference:

```
dotnet remove src/Infrastructure reference <old path>/MaxioAdvancedBilling.csproj
dotnet add src/Infrastructure reference <plugin root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj
```

The SDK needs the .NET 10 SDK to compile. SQL Server deployments get the `BillingClaims` table from the
`AddBillingClaims` migration, applied at startup like the others.
