# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the
system of record: no customer or subscription data is stored locally.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans = non-archived products of the configured product family (`truncated` flags an incomplete list) |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Ensure a Maxio customer for the caller, subscribe them (201 new, 200 when an equivalent subscription already exists) |
| `GET /api/my-subscriptions` | The caller's subscriptions with plan, price, state and next billing date |
| `POST /api/subscriptions/{subscriptionId}/switch` `{ "planHandle": "..." }` | Immediate product change to another offered plan |
| `POST /api/subscriptions/{subscriptionId}/cancel` | Immediate cancellation (repeat-safe) |

All require a JWT from `POST /api/authenticate`; the shopper is the token's name claim. Every write is
idempotent per intent (find by key → write → re-find on failure), so double clicks, retries and dropped
connections never create a second customer or subscription.

### Configuration (`Maxio:` section)

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Secret. Development: user-secrets. Elsewhere: environment (`Maxio__ApiKey`) or a secret store |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Selects the Maxio site (sandbox or live) |
| `Maxio:ProductFamilyHandle` | yes | Family whose products are offered as plans |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address instead of the subdomain-derived one |
| `Maxio:AttemptTimeoutSeconds` / `ReadBudgetSeconds` / `WriteBudgetSeconds` | no | 15 / 30 / 45 |

The host refuses to start when a required key is missing. Local setup from the sandbox environment variables:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

### SDK reference

The Maxio .NET SDK is not on NuGet; it ships as source with the `maxio` Claude Code plugin and is referenced
through the `MaxioSdkProject` MSBuild property in `PublicApi.csproj` (default: the plugin path on the machine
this was built on). On another machine or CI, install the plugin and pass `-p:MaxioSdkProject=<path to
MaxioAdvancedBilling.csproj>`. The SDK needs the .NET 10 SDK to compile (`global.json` rolls forward to it);
PublicApi itself still targets `net8.0`.

Subscriptions are created with invoice-based collection (`remittance` on Relationship Invoicing sites,
`invoice` on statement-based sites, chosen from the site's settings), because shoppers subscribe without
card capture. Plan switches take effect immediately; the new price applies from the next billing period.
