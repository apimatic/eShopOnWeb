# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run in parallel with the one-time Catalog → Basket → Order flow. Maxio Advanced
Billing is the system of record: nothing about subscriptions is stored locally.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans on offer: the products of the configured Maxio product family |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe the signed-in shopper (201 when created, 200 when that live subscription already existed) |
| `GET /api/my-subscriptions` | The shopper's subscriptions, newest first |
| `POST /api/subscriptions/{subscriptionId}/switch` `{ "planHandle": "..." }` | Move a subscription to another plan, effective immediately |
| `POST /api/subscriptions/{subscriptionId}/cancel` | Cancel a subscription immediately |

All require a JWT from `POST /api/authenticate`; the shopper is the token's user name, which is also the Maxio
customer `reference`. Every write can be repeated safely: a double click, a client retry or a dropped connection
re-checks Maxio and returns the existing result instead of acting twice.

### Configuration

Bound from the `Maxio` section. Never commit values; in development use user-secrets:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "<api key>"
dotnet user-secrets set "Maxio:Subdomain" "<site subdomain>"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<product family handle>"
# optional: use this base address verbatim instead of https://<subdomain>.chargify.com
dotnet user-secrets set "Maxio:BaseUrl" "<https://...>"
```

Elsewhere, use environment variables (`Maxio__ApiKey`, ...) or a secret store. The host refuses to start when
`Maxio:ApiKey`, `Maxio:ProductFamilyHandle`, or both `Maxio:Subdomain` and `Maxio:BaseUrl` are missing.

### Building

The Maxio .NET SDK ships as source inside the `maxio` Claude Code plugin and is referenced through the
`MaxioSdkProject` MSBuild property (see `PublicApi.csproj`). If your plugin copy lives elsewhere, build with
`-p:MaxioSdkProject=<plugin>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. The SDK needs the
.NET 10 SDK to compile (`global.json` rolls forward); PublicApi still targets and runs on .NET 8.

Code: `Billing/` (SDK gateway, repeat-safe orchestration, settings) and `SubscriptionEndpoints/` (HTTP surface).
