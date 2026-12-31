# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring plans, alongside the one-time basket and order flow. Maxio is the system of record; the app
stores only short-lived claims that stop one write being requested twice.

All three routes need a bearer token from `POST /api/authenticate`.

| Route | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` with `{"planHandle":"..."}` | Subscribe. `201` when created, `200` when the plan was already held |
| `GET /api/my-subscriptions` | The signed-in shopper's subscriptions, ended ones included |

Failures: `400` no plan handle, `404` unknown plan, `409` the same request is in progress or unconfirmed,
`422` Maxio refused it, `502`/`503`/`504` Maxio unavailable, throttling or too slow.

No card is captured, so subscriptions are created with invoice (`remittance`) collection.

### Configuration

The host will not start without these.

| Key | Value |
| --- | --- |
| `Maxio:ApiKey` | Site API key (secret) |
| `Maxio:Subdomain` | Site subdomain; not needed when `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | Product family whose products are the plans |
| `Maxio:BaseUrl` | Optional API base address, used as given. Needed for a site that is not on the US host |

For development, from the repository root (bash; in PowerShell use `$env:MAXIO_API_KEY` and so on):

```bash
dotnet user-secrets --project src/PublicApi set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets --project src/PublicApi set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets --project src/PublicApi set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

Elsewhere, use the host's secret store or `Maxio__ApiKey`-style environment variables.

### Building

The Maxio SDK is not on NuGet. `src/Infrastructure.Maxio` references it as source from the
`maxio-advanced-billing` plugin, by default at `../marketplace/plugins/maxio-advanced-billing` relative to
the repository. If yours is elsewhere, set the `MaxioSdkProject` property or environment variable to the
path of `MaxioAdvancedBilling.csproj`. It needs the .NET 10 SDK.

### Known limits

- With `UseOnlyInMemoryDatabase=true`, duplicate protection covers a single running instance. Use SQL
  Server when running more than one.
- A shopper is matched to a Maxio customer by the reference `eshop:<user name>`, so two deployments
  sharing one Maxio site share customers.
- Changing plan and cancelling are not offered here.
