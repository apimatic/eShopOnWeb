# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Recurring-subscription billing runs alongside the one-time Catalog → Basket → Order flow, with
Maxio Advanced Billing as the billing system of record. All three endpoints need a JWT (get one from
`POST /api/authenticate`); the caller's identity comes from the token.

| Endpoint | What it does |
| --- | --- |
| `GET /api/subscription-plans` | Lists the plans: the active products of the configured Maxio product family that need no card. `isComplete` is false if the list was cut off at the page cap. |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Makes sure a Maxio customer exists for the user (customer `reference` = user name), then subscribes them. Returns **201** `created`, **200** `already_subscribed` (repeat or concurrent submit, or a subscription already held at Maxio), or **202** `pending_confirmation` (Maxio's answer was lost; settled on the next read). Error responses: **400** for an unknown plan, **409** while another request for the same plan is still running, **422** when Maxio rejects the request (the reason is included), **502/503/504** when billing is unavailable. |
| `GET /api/my-subscriptions` | The user's subscriptions as Maxio holds them (plan, price, state, `nextBillingAt`, collection method), plus any unconfirmed requests. |

No card is captured, so subscriptions are billed by invoice. The app reads the site's invoicing
architecture and sends `payment_collection_method` = `remittance` on Relationship Invoicing sites
and `invoice` on statement-based sites.

Duplicate protection: claim rows in `CatalogContext`, keyed by user and by (user, plan), are written
before each Maxio create, so a double-click never reaches Maxio twice. When a create's outcome is
unknown, the app looks the subscription up by the reference it sent instead of retrying the create.

### Configuration (`Maxio:` section, never committed)

| Key | Source | Required |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | yes |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | yes, unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | yes |
| `Maxio:BaseUrl` | optional override, used verbatim as the API base address | no |
| `Maxio:Environment` | `MAXIO_ENVIRONMENT` (`US` default, or `EU`) | no |

The host refuses to start if a required key is missing. For local development, load the values into
user-secrets from your environment:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
dotnet user-secrets set "Maxio:Environment" "$MAXIO_ENVIRONMENT"
```

In a deployment, supply them as environment variables `Maxio__ApiKey`, `Maxio__Subdomain`, and so on,
or through your secret store. Tuning keys with defaults: `Maxio:AttemptTimeoutSeconds` (10),
`Maxio:RequestBudgetSeconds` (30), `Maxio:ReconcileBudgetSeconds` (15), `Maxio:PlanCacheSeconds` (60),
`Maxio:MaxPlanPages` (10).

**SDK reference:** `PublicApi.csproj` references the Maxio Advanced Billing .NET SDK as source,
from the Claude Code `maxio` plugin's install directory (`../../../marketplace/plugins/maxio/sdk/dotnet/...`).
That path only exists on a machine where the plugin is installed there. Elsewhere, re-point the
`ProjectReference` with `dotnet remove reference` / `dotnet add reference`.
