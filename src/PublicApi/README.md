# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscriptions (Maxio Advanced Billing)

Recurring plans sit beside the one-time basket checkout. Maxio is the system of record; all endpoints need a bearer token from `POST api/authenticate`, and the shopper is taken from the token.

| Endpoint | Purpose |
| --- | --- |
| `GET api/subscription-plans` | Plans in the configured product family |
| `POST api/subscriptions` with `{ "planHandle": "..." }` | Subscribe. `201` when created, `200` when the shopper already holds that plan |
| `GET api/my-subscriptions` | The shopper's subscriptions with price, state and next billing date |

No card is collected, so subscriptions are created for remittance (invoice) billing.

### Configuration

The host will not start without these. Keep the values in user-secrets or environment variables (`Maxio__ApiKey`, ...), never in `appsettings*.json`.

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key |
| `Maxio:Subdomain` | Site subdomain (not needed when `BaseUrl` is set) |
| `Maxio:ProductFamilyHandle` | Product family whose plans are offered |
| `Maxio:BaseUrl` | Optional. Used as the API address instead of the one derived from the subdomain |
| `Maxio:Environment` | Optional. `US` (default) or `EU` |

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
```

User-secrets are only loaded when `ASPNETCORE_ENVIRONMENT=Development`.

### Duplicate protection

A shopper maps to the Maxio customer with reference `eshop-<user name>`. Before creating a customer or subscription the app inserts a row in `BillingClaims` (primary key per shopper, or per shopper and plan), so concurrent requests cannot both reach Maxio. Creates are never retried; if a connection drops, the app reads Maxio to find out what happened, and answers `503` while it can't tell.

With `UseOnlyInMemoryDatabase=true` the claims last only as long as the process and protect a single instance. Existing customers and subscriptions are still found in Maxio after a restart. With SQL Server, the `AddBillingClaims` migration is applied with the other catalog migrations at startup.

### The SDK reference

The Maxio .NET SDK is referenced as source from the `maxio-advanced-billing` plugin, not from NuGet. If the plugin lives somewhere else, set `MaxioSdkRoot` to its `sdk/dotnet` folder. Builds without the plugin (CI, `docker build`) cannot compile PublicApi.
