# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time basket/order flow, and Maxio is the billing system of record. The
endpoints all require a JWT bearer token, which you get from `POST api/authenticate`:

| Endpoint | What it does |
| --- | --- |
| `GET api/subscription-plans` | Lists the non-archived products of the configured product family. `isComplete` is `false` if the catalog was cut short. |
| `POST api/subscriptions` `{ "planHandle": "…" }` | Makes sure a Maxio customer exists for the caller (reference = user name) and subscribes them to the plan. Idempotent per user and plan: repeats, races and retries after a dropped call all return the same subscription. |
| `GET api/my-subscriptions` | Lists the caller's subscriptions from Maxio. |

Configuration is the `Maxio:` section. The host refuses to start without the required keys:

| Key | Source | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` or user-secrets | Required. |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` or user-secrets | Required unless `Maxio:BaseUrl` is set. Derives `https://{subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` or user-secrets | Required. The family whose products are offered as plans. |
| `Maxio:BaseUrl` | user-secrets, or `Maxio__BaseUrl` | Optional. When set, it is used as the API base address as-is (for an EU-hosted site, a proxy or a mock). |

Never put the values in appsettings or any other committed file. For local development:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

The Maxio .NET SDK is referenced as a project inside the locally installed `maxio` Claude Code plugin
(`../../../marketplace/plugins/maxio/sdk/dotnet/...`). Building needs that plugin at that path, so re-point the
`ProjectReference` in `PublicApi.csproj` if your copy is elsewhere.
