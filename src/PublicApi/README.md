# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the
system of record: nothing about customers or subscriptions is stored locally. Each shopper's Maxio customer is
found by `reference` = their eShopOnWeb user name.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans (products) of the configured Maxio product family |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe; idempotent per shopper and plan (201 new, 200 already held) |
| `GET /api/my-subscriptions` | The caller's subscriptions: plan, price, state, next billing date |
| `POST /api/subscriptions/{subscriptionId}/switch` `{ "planHandle": "..." }` | Move one of the caller's subscriptions to another plan |
| `POST /api/subscriptions/{subscriptionId}/cancel` | Cancel one of the caller's subscriptions immediately |

All five require a JWT from `POST /api/authenticate`. The caller is identified by the token, never by the body.
Errors come back as `{ statusCode, message, errors[], outcomeUnknown, correlationId }`. `outcomeUnknown: true`
(HTTP 504) means Maxio did not confirm a write; repeating the same request is safe.

### Configuration

Settings bind from the `Maxio:` section. The host refuses to start when a required one is missing.

| Key | Required | Source in development |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | yes, unless `Maxio:BaseUrl` is set | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | yes | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | no; when set, used verbatim as the API base address | — |

Never put these values in `appsettings*.json`. Load them into user-secrets for this project:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

In deployed environments, use environment variables (`Maxio__ApiKey`, …) or a secret store.

### Build notes

- The Maxio .NET SDK is built from the source shipped with the `maxio` Claude Code plugin (it is not on NuGet).
  `PublicApi.csproj` points at it through the `MaxioSdkProject` MSBuild property. Override it where the plugin
  lives elsewhere: `dotnet build -p:MaxioSdkProject=<path>/MaxioAdvancedBilling.csproj`.
- The SDK needs the .NET 10 SDK to build (`global.json` rolls forward to the latest installed major); the apps
  still target and run on .NET 8.
