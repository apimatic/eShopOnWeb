# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions, alongside the one-time Catalog → Basket → Order flow. Maxio is the system of record; nothing about a subscription is stored here.

| Endpoint (bearer token required) | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans: the products of the configured product family |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe the signed-in user. Safe to repeat |
| `GET /api/my-subscriptions` | The signed-in user's subscriptions |

`POST` answers `201` created, `200` already subscribed, `202` sent but not yet confirmed, `400` unknown plan, `409` a request for this user is still running, `422` refused by Maxio, `502`/`503` Maxio or its configuration at fault.

### Configuration

The host will not start without these. No value belongs in the repository: use user-secrets locally and your host's secret store elsewhere (`Maxio__ApiKey`, ...).

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key |
| `Maxio:Subdomain` | Site subdomain |
| `Maxio:ProductFamilyHandle` | Family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Used verbatim instead of the address derived from the subdomain (required for EU-hosted sites) |

```powershell
dotnet user-secrets --project src/PublicApi set "Maxio:ApiKey" $env:MAXIO_API_KEY | Out-Null
dotnet user-secrets --project src/PublicApi set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN | Out-Null
dotnet user-secrets --project src/PublicApi set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY | Out-Null
```

### Building

The Maxio SDK is not on NuGet; it ships as source with the `maxio-advanced-billing` plugin and needs the .NET 10 SDK to compile. `PublicApi.csproj` references it at a path relative to this machine's plugin install. Elsewhere, set the `MaxioSdkProject` MSBuild property (or environment variable) to your copy of `MaxioAdvancedBilling.csproj`. The `PublicApi` Docker build cannot see a project outside the repository.

### Behaviour worth knowing

- **One customer per user.** The Maxio customer reference is `eshop-user-` plus the lower-cased user name.
- **No card capture.** Subscriptions are billed by invoice (`remittance`, or `invoice` on legacy Statements sites).
- **No double subscribe.** A per-user row in `SubscriptionClaims` lets one request at a time through; a live subscription to the same plan is returned instead of creating another.
- **Lost replies.** Creates are never resent. The result is read back from Maxio, and reported as pending if it still cannot be seen.
- With the SQL Server provider, apply the `AddSubscriptionClaims` migration.

