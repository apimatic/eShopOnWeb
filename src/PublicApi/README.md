# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the
system of record: plans are the products of one Maxio product family, and each shopper is a Maxio customer whose
reference is derived from their user name. Nothing is stored locally.

| Route | What it does |
| --- | --- |
| `GET  /api/subscription-plans` | Plans on offer (the configured product family) |
| `POST /api/subscriptions` `{"planHandle":"…"}` | Subscribe; 201 when created, 200 when the shopper already holds a live subscription to that plan |
| `GET  /api/my-subscriptions` | The caller's subscriptions (plan, price, state, next billing date) |
| `POST /api/subscriptions/{id}/switch` `{"planHandle":"…"}` | Move one of the caller's subscriptions to another plan, immediately |
| `POST /api/subscriptions/{id}/cancel` | Cancel one of the caller's subscriptions, immediately |

All routes need a JWT from `POST /api/authenticate`; the caller is taken from the token. Errors come back as
`{statusCode, message, errors}`: 400 bad plan, 404 not your subscription, 409 wrong state, 422 refused by Maxio
(with Maxio's reasons), 502/503 Maxio unavailable or busy, 504 timed out or outcome unknown.

### Configuration

Settings are bound from the `Maxio` section. The host refuses to start when a required value is missing.

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Secret. Use user-secrets locally, or the `Maxio__ApiKey` environment variable / a secret store elsewhere |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site subdomain; the API base address becomes `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address when set (e.g. EU-hosted sites, proxies) |

Load them into user-secrets from the environment, so no value ever lands in a file in this repo:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

Shoppers never enter a card, so subscriptions are invoiced (`remittance` on Relationship Invoicing sites,
`invoice` on legacy Statements sites) and are not charged at signup.

### Building

The Maxio .NET SDK is not on NuGet; it ships as source in the `maxio` Claude Code plugin. `PublicApi.csproj`
references it via the `MaxioSdkProject` property. Its default path assumes the plugin's marketplace folder sits
next to this repository. Override it with `dotnet build -p:MaxioSdkProject=<path>/MaxioAdvancedBilling.csproj`.
The SDK needs the .NET 10 SDK to build; `global.json` rolls forward to it, and the apps still target `net8.0`.
