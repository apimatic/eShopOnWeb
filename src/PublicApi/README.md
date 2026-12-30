# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Recurring-subscription billing runs alongside the one-time Catalog → Basket → Order flow, with
[Maxio Advanced Billing](https://www.maxio.com/) as the billing system of record. The endpoints live in
`SubscriptionEndpoints/`. Every Maxio call goes through `Billing/MaxioSubscriptionBillingService.cs`.

| Endpoint | What it does |
| --- | --- |
| `GET /api/subscription-plans` | Lists the non-archived products of the configured product family. |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Ensures a Maxio customer for the caller, then subscribes it to the plan. Idempotent. |
| `GET /api/my-subscriptions` | Lists the caller's subscriptions: plan, price, state and next billing date. |
| `POST /api/subscriptions/{id}/switch` `{ "planHandle": "..." }` | Moves one of the caller's subscriptions to another plan, effective immediately. The change is prorated and the billing date is kept. |
| `POST /api/subscriptions/{id}/cancel` | Cancels one of the caller's subscriptions, effective immediately. |

All five endpoints require a JWT from `POST /api/authenticate`, and the caller is taken from the token.
A subscription id that doesn't belong to the caller answers 404. Repeated or concurrent requests
(double clicks, retries, a dropped connection) are reconciled against Maxio's own records, so each one
results in exactly one customer, subscription, plan change or cancellation.

No card is captured. Subscriptions are collected by invoice (`remittance` on Relationship Invoicing
sites, `invoice` on statement-based sites). The service reads the site's architecture once at the
first subscribe.

### Configuration

Settings come from the `Maxio:` section. The host refuses to start if a required value is missing.

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Site API key, a secret. Never put it in `appsettings*.json`. |
| `Maxio:Subdomain` | yes | Site subdomain. The API base becomes `https://<subdomain>.chargify.com`. |
| `Maxio:ProductFamilyHandle` | yes | Handle of the product family whose products are offered as plans. |
| `Maxio:BaseUrl` | no | When set, used verbatim as the API base address instead of the one derived from the subdomain (EU sites, proxies, mocks). |

For local development, load the values into user-secrets once:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

Deployments can set `Maxio__ApiKey`-style variables instead. As a lowest-priority fallback, the host
also reads `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_DEFAULT_PRODUCT_FAMILY` directly. The
client is created once per process, so a rotated key takes effect after a restart.

### Building

The Maxio .NET SDK is not on NuGet. It ships as source inside the `maxio` Claude Code plugin, and
`PublicApi.csproj` references it through the `MaxioSdkProject` MSBuild property. The default path
assumes the plugin marketplace is checked out next to this repository. Elsewhere, build with
`-p:MaxioSdkProject=<path>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. The SDK
needs the .NET 10 SDK to compile; `global.json` rolls forward to it, and PublicApi still targets
`net8.0`. The PublicApi `Dockerfile` does not copy the SDK source, so container builds need it added
to the build context first.
