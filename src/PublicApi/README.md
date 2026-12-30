# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the existing catalog/basket/order flow, with Maxio Advanced Billing as the
system of record. Nothing is stored locally: plans, the shopper's Maxio customer and their subscriptions are read
from Maxio on every request (plans are cached for 60 seconds).

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Non-archived products of the configured product family (`truncated` is true if the catalog exceeds 2,000 products) |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Find-or-create the shopper's Maxio customer, then subscribe. 201 = created, 200 = already held (double-click safe) |
| `GET /api/my-subscriptions` | The caller's subscriptions: plan, price, state, next billing date |
| `POST /api/subscriptions/{subscriptionId}/switch` `{ "planHandle": "..." }` | Move one of the caller's subscriptions to another plan (prorated; billing date kept) |
| `POST /api/subscriptions/{subscriptionId}/cancel` | Cancel one of the caller's subscriptions immediately |

All five require a JWT from `POST /api/authenticate`; the shopper is the token's user. Subscriptions are invoice-billed
(`remittance`, or `invoice` on legacy sites), so no card is captured.

**Configuration** (section `Maxio`; nothing is hard-coded, and the host refuses to start when a value is missing):

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key (HTTP Basic username) |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Base becomes `https://{Subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are the plans |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address instead of deriving it from the subdomain |

Development: keep the values in user-secrets, never in `appsettings*.json`:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

Elsewhere, supply the same keys through the deployment's configuration (e.g. `Maxio__ApiKey` environment variables or a
secret store). A rotated key takes effect after a restart.

The Maxio SDK is referenced as a project from the locally installed Maxio Claude Code plugin
(`PublicApi.csproj` → `marketplace/plugins/maxio/sdk/dotnet/...`). It is not on NuGet, so a machine or CI runner
without the plugin at that path cannot build PublicApi until the reference is re-pointed. Building it needs the .NET 10 SDK
(the SDK source uses C# 14); `global.json` rolls forward to it, and the app still runs on the ASP.NET Core 8 runtime.
