# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Recurring-subscription billing runs alongside the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the system of record. Code: `Billing/` (SDK client, call budgets, error translation, `Converge`) and `SubscriptionEndpoints/`.

| Endpoint | Auth | What it does |
| --- | --- | --- |
| `GET /api/subscription-plans` | JWT | Products of the configured Maxio product family. `truncated: true` means the listing hit the page cap. |
| `POST /api/subscriptions` `{ "planHandle": "eshop-pro" }` | JWT | Ensures a Maxio customer for the caller (reference = username), then subscribes. Idempotent per (user, plan): `201` when created, `200` with the same subscription on any repeat. |
| `GET /api/my-subscriptions` | JWT | The caller's subscriptions: plan, price, state, next billing date. |

Errors use `{ "StatusCode", "Message" }`. `400` means an unknown plan or a missing `planHandle`. `422` means Maxio refused, with its reasons. `502`/`503` mean the billing system is unavailable or misconfigured (`503` carries `Retry-After`, and repeating the same request is safe).

### Configuration (`Maxio:` section; never commit values)

| Key | Source on a dev box | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | user-secrets, or env `MAXIO_API_KEY` | required |
| `Maxio:Subdomain` | user-secrets, or env `MAXIO_SITE_SUBDOMAIN` | required unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | user-secrets, or env `MAXIO_DEFAULT_PRODUCT_FAMILY` | required; the family's handle, never its id |
| `Maxio:BaseUrl` | optional | when set, used verbatim as the API base address instead of `https://{subdomain}.chargify.com` |

The host refuses to start when a required key is missing or blank. Load the keys once with:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

The Maxio SDK is referenced as a local project from the `maxio` Claude Code plugin install (`PublicApi.csproj`). A machine without the plugin at that path must re-point that `<ProjectReference>`.
