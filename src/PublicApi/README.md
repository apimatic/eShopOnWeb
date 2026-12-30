# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Recurring-subscription billing runs alongside the one-time Catalog → Basket → Order flow. Maxio is the
system of record: no customer or subscription state is stored locally.

| Endpoint (JWT required) | What it does |
| --- | --- |
| `GET /api/subscription-plans` | Products of the configured Maxio product family |
| `POST /api/subscriptions` `{"planHandle": "..."}` | Ensures a Maxio customer for the caller, then subscribes them. Idempotent per (user, plan): `201` when created, `200` with `created: false` on a repeat |
| `GET /api/my-subscriptions` | The caller's subscriptions in the family: plan, price, state, next billing date |
| `POST /api/subscriptions/{subscriptionId}/switch` `{"planHandle": "..."}` | Immediate plan change (no proration; the new price applies from the next period) |
| `POST /api/subscriptions/{subscriptionId}/cancel` | Immediate cancellation (repeat-safe) |

Code: `Billing/` (settings, SDK client registration, `MaxioSubscriptionBillingService`, `Converge`), `SubscriptionEndpoints/`.

### Configuration

Settings bind from the `Maxio:` section and are validated at startup. The host refuses to start when a required one is missing.

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Maxio API key (HTTP Basic username; the password is `x`) |
| `Maxio:Subdomain` | yes, unless `Maxio:BaseUrl` is set | Site subdomain, giving `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | yes | Family whose products are the offered plans |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address when set |

Never put values in `appsettings*.json`. For local development use user-secrets:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Deployments can set `Maxio__ApiKey` etc., or the `MAXIO_API_KEY` / `MAXIO_SITE_SUBDOMAIN` /
`MAXIO_DEFAULT_PRODUCT_FAMILY` environment variables. The `MAXIO_*` variables are the lowest-priority source.

Subscriptions are created with invoice-based collection (`remittance` on Relationship Invoicing sites,
`invoice` on statement-based sites, detected from the site), so no card is captured at signup.

### SDK reference

The Maxio .NET SDK ships as source inside the `maxio` Claude Code plugin, not on NuGet. `PublicApi.csproj`
references it through the `MaxioSdkProject` MSBuild property, which defaults to this machine's plugin path.
On another machine, pass `-p:MaxioSdkProject=<plugin>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`.
Building requires the .NET 10 SDK, because the SDK project uses C# 14. `global.json` rolls forward to it.
