# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions (Maxio Advanced Billing)

Recurring subscriptions run beside the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the
system of record for customers and subscriptions. All three endpoints require a PublicApi JWT
(`POST /api/authenticate`), and the shopper is always the token's user.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans offered: the products of the configured Maxio product family. `isTruncated` is true when the list hit the page cap. |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe. `201 created`; `200 already_subscribed` on a repeat (no second customer or subscription); `202 pending_confirmation` when Maxio may have created it but did not confirm (settled on the next call); `400` unknown plan; `409` already subscribed to another plan of the family, or another request in flight; `422` Maxio refused (message included); `502`/`503` Maxio unavailable or misconfigured. |
| `GET /api/my-subscriptions` | The shopper's subscriptions as Maxio reports them: plan, price, state and next billing date. |

### Configuration (`Maxio:` section)

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Secret. Never put it in appsettings: use user-secrets (development) or environment/secret store (`Maxio__ApiKey`). |
| `Maxio:Subdomain` | yes, unless `Maxio:BaseUrl` is set | Maxio site subdomain. |
| `Maxio:ProductFamilyHandle` | yes | The product family whose products are offered as plans. |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address instead of the one derived from the subdomain. |
| `Maxio:Environment` | no | `US` (default) or `EU`. |
| `Maxio:PaymentCollectionMethod` | no | Default `remittance` (invoiced; no card needed). Use `invoice` on legacy statement-based sites. |
| `Maxio:AttemptTimeoutSeconds`, `Maxio:MaxPlanPages` | no | Defaults 15 and 5. |

The host refuses to start when a required key is missing or malformed. For local development:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

The Maxio .NET SDK is not on NuGet: it ships as source inside the `maxio` Claude Code plugin.
`src/Infrastructure/Infrastructure.csproj` references it by path. If your plugin checkout sits elsewhere, override
the path with `-p:MaxioSdkProject=<path to MaxioAdvancedBilling.csproj>`.
