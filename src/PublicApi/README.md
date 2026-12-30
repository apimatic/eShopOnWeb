# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. Maxio is the system of record: nothing about customers or subscriptions is stored locally.

| Route (JWT required) | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans of the configured product family (`truncated` flags a partial list) |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Find-or-create the shopper's Maxio customer and subscribe (201 created, 200 if already held) |
| `GET /api/my-subscriptions` | The caller's subscriptions, all states, newest first |
| `POST /api/subscriptions/{subscriptionId}/switch` `{ "planHandle": "..." }` | Move a subscription to another offered plan |
| `POST /api/subscriptions/{subscriptionId}/cancel` | Cancel a subscription immediately |

Every write is idempotent per intent. A double click, a client retry or a dropped connection returns the same success and never creates a second customer or subscription.

### Configuration

Settings bind from the `Maxio:` section. The host refuses to start if a required one is missing:

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key (HTTP Basic username; the password is `x`) |
| `Maxio:Subdomain` | yes, unless `BaseUrl` is set | Site subdomain; base address `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | yes | Product family whose plans are offered |
| `Maxio:BaseUrl` | no | When set, used verbatim as the API base address |

Keep values out of the repository. For development, use user-secrets:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

Elsewhere, use environment variables (`Maxio__ApiKey`, …) or a secret store.

### Building

The Maxio .NET SDK ships as source inside the `maxio` Claude Code plugin; it is not on NuGet. `PublicApi.csproj` references it through the `MaxioSdkProject` MSBuild property, which defaults to the plugin's location relative to this clone. Point it at your copy with `dotnet build -p:MaxioSdkProject=<path>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` (or an environment variable of that name). The SDK needs the .NET 10 SDK to compile. `global.json` rolls forward to it, and the app still targets `net8.0`.
