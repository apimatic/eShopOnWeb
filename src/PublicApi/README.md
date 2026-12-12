# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

This adds recurring subscriptions alongside the existing one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the billing system of record. Every endpoint requires a JWT from `POST /api/authenticate`, and the caller's identity comes from the token.

| Endpoint | What it does |
| --- | --- |
| `GET /api/subscription-plans` | Lists the non-archived products of the configured Maxio product family. Returns `truncated: true` if the list was cut short at the paging cap. |
| `POST /api/subscriptions` `{ "planHandle": "...", "firstName"?, "lastName"? }` | Ensures a Maxio customer exists for the caller, then subscribes them. Returns `201 created`, or `200 existing` when the caller already has this plan (nothing new is created), or `202 pending` when Maxio's answer was lost (it is confirmed later by `GET /api/my-subscriptions`). A concurrent duplicate gets `409`. Maxio validation errors come back as `422` with `Errors`. |
| `GET /api/my-subscriptions` | The caller's subscriptions as Maxio reports them: plan, price, state and next billing date. |

Code: `Billing/` holds the SDK gateway, plan catalog, claim store and subscribe service, and `SubscriptionEndpoints/` holds the endpoints. The claim entities are in `ApplicationCore/Entities/SubscriptionAggregate`, and their EF configuration and migration are in Infrastructure.

### Configuration

Values are bound from the `Maxio:` section. None live in the repository, and the host refuses to start when a required one is missing.

| Key | Source | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` env var, or user-secrets | required |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` env var, or user-secrets | required unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` env var, or user-secrets | the family whose products are offered |
| `Maxio:BaseUrl` | optional | when set, used verbatim as the API base address |
| `Maxio:AttemptTimeoutSeconds` / `RequestBudgetSeconds` / `ReconcileTimeoutSeconds` / `ReadMaxRetries` / `PlanCacheSeconds` / `ClaimLeaseSeconds` | optional | defaults 15 / 45 / 20 / 3 / 60 / 120 |

Local development:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

### The SDK reference

The Maxio .NET SDK is not on NuGet; it ships as source inside the `maxio` Claude Code plugin. `PublicApi.csproj` references it through the MSBuild property `MaxioSdkProject`, which defaults to this machine's plugin install path. Anywhere else, build with `-p:MaxioSdkProject=<path>/MaxioAdvancedBilling.csproj`, or set the `MaxioSdkProject` environment variable.

### Behaviour worth knowing

- **No card is captured.** Maxio charges at signup under automatic collection and refuses when no payment method is on file. So subscriptions are created with `payment_collection_method` = `remittance` on Relationship Invoicing sites, or `invoice` on legacy Statements sites. The site type is read from Maxio and cached for an hour. Maxio therefore issues invoices instead of charging a card.
- **Duplicates.** A row in the app database is claimed before every Maxio write. The primary key is the user for the customer, and user + plan for the subscription. Writes are sent once (no SDK resend). When an answer is lost, the code re-reads Maxio by the reference the write carried. Maxio customers use a deterministic, PII-free reference (`eshop-<hash of user name>`), so restarts and other instances find the same customer.
- **In-memory database.** With `UseOnlyInMemoryDatabase=true` the claims are lost on restart. After a restart, the existing Maxio customer is found by reference, and a live subscription to the same plan is reused instead of being created again.
