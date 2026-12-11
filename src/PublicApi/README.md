# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Basket/Order checkout. Maxio Advanced Billing is the
system of record. All three endpoints need a JWT from `POST /api/authenticate`, and the caller's identity comes from the token.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans on offer: the non-archived products of the configured Maxio product family (`truncated: true` means the list is partial). |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Ensures a Maxio customer exists for the caller and subscribes them. Returns `201` when it creates the subscription and `200` when the caller already had it. A concurrent duplicate gets `409`. `202` means the outcome is not confirmed yet. |
| `GET /api/my-subscriptions` | The caller's subscriptions as Maxio holds them (plan, price, state, next billing date). |

Subscriptions are invoiced, not card-charged. The payment collection method is `remittance` on Relationship Invoicing
sites and `invoice` on statement-based sites, chosen from the site's own configuration.

### Configuration (`Maxio:` section; nothing is hard-coded)

| Key | Environment variable | Required |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | yes (secret) |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | yes, unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | yes |
| `Maxio:BaseUrl` | `MAXIO_BASE_URL` | no. When set, it is used verbatim as the API base address. |
| `Maxio:Environment` | `MAXIO_ENVIRONMENT` | no. `EU` selects the EU host; anything else selects the US host. |

The host refuses to start when a required key is missing. For local development, load the values into user-secrets without
writing them anywhere in the repository:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Build note: `PublicApi.csproj` references the Maxio .NET SDK *project* that ships inside the locally installed `maxio`
Claude Code plugin, through a relative path that leaves the repository. A machine without the plugin at that location (CI,
Docker builds) cannot build PublicApi until that reference is re-pointed at a copy of the SDK.
