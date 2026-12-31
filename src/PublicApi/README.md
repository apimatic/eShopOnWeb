# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing

Shoppers can subscribe to recurring plans. [Maxio Advanced Billing](https://www.maxio.com) is the system of record; the catalog, basket and order flow is not involved.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | The plans on offer: the products of the configured Maxio product family |
| `POST /api/subscriptions` | Subscribes the caller: `{ "planHandle": "<handle>" }`. 201 created, 200 already subscribed, 202 sent but not confirmed yet |
| `GET /api/my-subscriptions` | The caller's subscriptions, read from Maxio |

All three need a bearer token from `POST /api/authenticate`. The shopper is always the one the token names.

### Configuration

| Key | Required | Value |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key of the Maxio site |
| `Maxio:Subdomain` | unless `Maxio:BaseUrl` is set | Subdomain of the Maxio site |
| `Maxio:ProductFamilyHandle` | yes | Handle of the product family that holds the plans |
| `Maxio:BaseUrl` | no | API base address, used as is instead of the one derived from the subdomain (EU sites, proxies, mocks) |

PublicApi does not start when a required key is missing. Keep the values out of the repository; from this folder, for local development:

```
dotnet user-secrets set "Maxio:ApiKey" "<key>"
dotnet user-secrets set "Maxio:Subdomain" "<subdomain>"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<handle>"
```

Elsewhere use environment variables (`Maxio__ApiKey`, ...) or a secret store. A changed key takes effect after a restart.

### The Maxio SDK

The SDK is not on NuGet. `Infrastructure.csproj` references its source inside the installed maxio-advanced-billing plugin, which needs the .NET 10 SDK to compile. If the plugin is somewhere else, set the `MaxioSdkProject` environment variable (or `-p:MaxioSdkProject=`) to the path of its `MaxioAdvancedBilling.csproj`.

### How duplicates are prevented

A shopper has at most one live subscription per plan. Before anything is created, a claim whose primary key is the reference sent to Maxio is stored in the `BillingClaims` table, so the database turns the second of two simultaneous requests away. Creates are sent once and never retried. If the answer is lost, the reference is looked up at Maxio; what cannot be confirmed is answered with 202 and settled the next time the shopper's subscriptions are read or the plan is requested again.
