# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring plans run alongside the one-time Catalog → Basket → Order flow. Maxio is the billing system of record.

| Endpoint | Auth | Purpose |
| --- | --- | --- |
| `GET /api/subscription-plans` | JWT | Plans (products) in the configured Maxio product family |
| `POST /api/subscriptions` `{ "planHandle": "eshop-pro" }` | JWT | Subscribe the caller. Returns 201 when created and 200 when the caller already has it (idempotent per user and plan) |
| `GET /api/my-subscriptions` | JWT | The caller's subscriptions as Maxio reports them |

Configuration comes from the `Maxio` section. The host refuses to start when a required key is missing. Never commit the values. Use user-secrets in development, or environment variables such as `Maxio__ApiKey` elsewhere.

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Maxio API key |
| `Maxio:Subdomain` | unless `Maxio:BaseUrl` is set | Site subdomain; the base URL is `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | yes | Handle of the product family whose products are offered as plans |
| `Maxio:BaseUrl` | no | When set, used verbatim as the API base address instead of the one derived from the subdomain |

```
dotnet user-secrets set "Maxio:ApiKey" "<api key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<site subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<family handle>" --project src/PublicApi
```

The Maxio .NET SDK is referenced as a project from the locally installed `maxio` Claude Code plugin (`marketplace/plugins/maxio/sdk/dotnet`, next to this repository). A machine without that plugin at that path cannot build PublicApi until the `ProjectReference` in `PublicApi.csproj` is re-pointed.
