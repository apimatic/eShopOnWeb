# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions, alongside the one-time cart and checkout. Maxio is the record of customers and
subscriptions. All three endpoints need a bearer token from `POST /api/authenticate`.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Products of the configured product family |
| `POST /api/subscriptions` with `{ "productHandle": "..." }` | Subscribe: `201` when created, `200` when you already have a live subscription to that plan |
| `GET /api/my-subscriptions` | Plan, price, state and next billing date |

### Settings

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site subdomain (US host) |
| `Maxio:ProductFamilyHandle` | yes | Family whose products are offered |
| `Maxio:BaseUrl` | no | API base address, used as-is instead of the subdomain (e.g. a non-US host) |

The host does not start if a required setting is blank. Keep values out of the repository; in development use
user-secrets (bash shown):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Elsewhere use the same keys as environment variables (`Maxio__ApiKey`, ...).

### Behaviour worth knowing

- Subscriptions are created with invoice (`remittance`) collection, because the app captures no card.
- The billing customer's reference is `eshop:<user name, lower case>`.
- A claim row (`BillingClaims` in the catalog database) stops concurrent requests from writing twice. With
  `UseOnlyInMemoryDatabase=true` it lasts for one run and one instance; use SQL Server when running more than one.
- If Maxio's answer to a create is lost and cannot be confirmed, the API answers `503` and will not create
  again until the subscription is found or two minutes have passed.

### Building

The Maxio SDK is not on NuGet. `PublicApi.csproj` references the source shipped with the
`maxio-advanced-billing` Claude plugin; set the `MaxioSdkProject` property or environment variable to its
`MaxioAdvancedBilling.csproj` if yours is elsewhere. A machine without it (including the current Docker build
context and CI workflow) cannot build PublicApi. Building needs the .NET 10 SDK.
