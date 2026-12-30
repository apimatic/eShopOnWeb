# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run in parallel to the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the
system of record: nothing about customers or subscriptions is stored locally.

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/api/subscription-plans` | Plans (products) of the configured product family |
| POST | `/api/subscriptions` | Subscribe the caller: `{ "planHandle": "..." }`. 201 when created, 200 when the caller already held it |
| GET | `/api/my-subscriptions` | The caller's subscriptions (plan, price, state, next billing date) |
| POST | `/api/subscriptions/{subscriptionId}/switch` | Move one of the caller's subscriptions to `{ "planHandle": "..." }` |
| POST | `/api/subscriptions/{subscriptionId}/cancel` | Cancel one of the caller's subscriptions immediately |

All routes require a JWT from `POST /api/authenticate`; the caller's identity comes only from the token. Every write
is idempotent: a repeated, concurrent or interrupted request returns the same outcome and never creates a second
customer or subscription (see `Billing/Converge.cs`).

### Configuration

Bound from the `Maxio` section; the host refuses to start when a required key is missing.

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Secret. Never put it in `appsettings*.json`. |
| `Maxio:Subdomain` | unless `Maxio:BaseUrl` is set | The Maxio site, e.g. a sandbox site |
| `Maxio:ProductFamilyHandle` | yes | The family whose products are offered as plans |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address instead of the subdomain-derived one |

Local development uses user-secrets (this project already has a `UserSecretsId`). From a shell that has the sandbox
variables set:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

Deployments supply the same keys through their secret store or environment variables (`Maxio__ApiKey`, ...).

### Building

The Maxio .NET SDK ships as source inside the `maxio` Claude Code plugin and needs the .NET 10 SDK to compile (the
apps still target `net8.0`; `global.json` rolls forward). `PublicApi.csproj` references it through the
`MaxioSdkProject` MSBuild property. Its default path assumes the plugin's `marketplace` folder sits next to this
repository; on another machine or CI, pass `-p:MaxioSdkProject=<path>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`.
