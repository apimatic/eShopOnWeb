# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring plans, alongside the one-time basket/order flow. Maxio is the record of who is subscribed to what.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe the caller: `201` when created, `200` when they already hold that plan |
| `GET /api/my-subscriptions` | The caller's subscriptions |

All three need a bearer token from `POST /api/authenticate`. A shopper holds one live subscription at a time, and subscriptions are billed by invoice (no card is captured).

### Configuration

PublicApi will not start without these. Keep them in user-secrets or your secret store, never in `appsettings*.json`.

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key |
| `Maxio:Subdomain` | Site subdomain (US hosting) |
| `Maxio:ProductFamilyHandle` | Product family whose products are the plans |
| `Maxio:BaseUrl` | Optional. Used as given instead of the address derived from the subdomain |

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
```

### Building

The Maxio SDK is referenced as source from the `maxio-advanced-billing` plugin, not from NuGet. If the plugin is somewhere other than the path in `src/Infrastructure.Maxio/Infrastructure.Maxio.csproj`, set `MaxioSdkProject` (MSBuild property or environment variable) to its `MaxioAdvancedBilling.csproj`. The PublicApi Docker image does not build until the SDK is inside the Docker context.
