# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Recurring-subscription billing runs alongside the one-time Catalog → Basket → Order flow, and Maxio Advanced Billing is the system of record. Nothing about subscriptions is stored locally. Every endpoint requires a JWT from `POST /api/authenticate`, and the caller's identity comes only from that token.

| Endpoint | Body | Result |
| --- | --- | --- |
| `GET /api/subscription-plans` | | The plans (products) of the configured Maxio product family, plus a `truncated` flag |
| `POST /api/subscriptions` | `{ "planHandle": "eshop-pro" }` | `201` when it creates the subscription. `200` with `outcome: AlreadyInEffect` when the caller already holds a live subscription to that plan. It never creates a second customer or subscription |
| `GET /api/my-subscriptions` | | The caller's subscriptions in every state, each with `isActive` |
| `POST /api/subscriptions/{subscriptionId}/switch` | `{ "planHandle": "basic-plan" }` | Immediate plan change. Sending it again returns the subscription unchanged |
| `POST /api/subscriptions/{subscriptionId}/cancel` | | Immediate cancellation. Sending it again returns the subscription unchanged |

`productHandle` is accepted as an alias of `planHandle`.

Errors come back as `{ StatusCode, Message, Errors }`:

| Status | Meaning |
| --- | --- |
| `400` | Plan not offered, missing plan, or malformed id |
| `404` | Not your subscription |
| `409` | Subscription not active |
| `422` | Maxio refused the request; `Errors` carries Maxio's messages |
| `502` | Maxio failed or the integration is misconfigured |
| `503` | Maxio unreachable, or the outcome of a write is unknown. Check `GET /api/my-subscriptions` before retrying |

New subscriptions use invoice-style collection: `remittance` on Relationship Invoicing sites, `invoice` on Statements sites. No card is captured, so renewals produce invoices that are paid or recorded in Maxio.

### Configuration

The settings are bound from the `Maxio` section. None of them goes into any file in this repository.

| Key | Source (development) | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Secret |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | The base URL is derived from it |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | The family whose products are offered |
| `Maxio:BaseUrl` | (optional) | When set, used verbatim as the API base address |

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

In other environments, supply them through host configuration, for example the environment variables `Maxio__ApiKey`, `Maxio__Subdomain` and so on. The host refuses to start when a required key is missing or blank.

### Building

The Maxio .NET SDK ships as source inside the `maxio` Claude Code plugin and is not on NuGet. `src/Infrastructure/Infrastructure.csproj` references it through the MSBuild property `MaxioSdkProject`. The default path assumes the plugin is checked out next to this repository. On other machines, and in CI or Docker builds, pass `-p:MaxioSdkProject=<path>/MaxioAdvancedBilling.csproj`. The SDK needs the .NET 10 SDK to compile; `global.json` rolls forward to it, and the app itself still targets `net8.0`.
