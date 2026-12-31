# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing

Recurring plans, billed by [Maxio Advanced Billing](https://www.maxio.com/). Maxio is the system of record; the only local data is the `BillingClaims` table, which keeps concurrent requests from creating the same customer or subscription twice.

All three endpoints need a bearer token from `POST /api/authenticate`.

| Endpoint | Result |
| --- | --- |
| `GET /api/subscription-plans` | The products of the configured Maxio product family |
| `POST /api/subscriptions` with `{"planHandle": "..."}` | `201` for a new subscription, `200` with `alreadySubscribed: true` when the user already holds the plan |
| `GET /api/my-subscriptions` | The user's subscriptions, ended ones included |

Errors: `400` no plan given, `404` plan not on offer, `409` the same request is still being processed, `422` refused, `502` configuration or provider fault, `503` provider unavailable or the outcome is not confirmed yet.

### Configuration

The host does not start when a required key is missing.

| Key | |
| --- | --- |
| `Maxio:ApiKey` | Required. A secret: keep it in user-secrets or a secret store, never in `appsettings*.json` |
| `Maxio:Subdomain` | Required unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | Required. The family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Used as the API base address as it is, for example for a proxy or an EU site |

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

### Building

The Maxio SDK is source inside the `maxio-advanced-billing` plugin, not a NuGet package, and needs the .NET 10 SDK to compile. If the plugin is not at the default location, set the environment variable `MaxioSdkProject` to the full path of its `MaxioAdvancedBilling.csproj`. The Dockerfile and the CI workflow have neither yet, so they cannot build this project as they are.
