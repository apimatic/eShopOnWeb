# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans on offer: the products of the configured Maxio product family |
| `POST /api/subscriptions` | Subscribe the caller: `{ "planHandle": "<handle>" }`. 201 when created, 200 with the existing subscription when repeated |
| `GET /api/my-subscriptions` | The caller's subscriptions, read live from Maxio |

All three require a bearer token from `POST /api/authenticate`.

### Configuration

The host refuses to start while a required key is missing.

| Key | Value |
| --- | --- |
| `Maxio:ApiKey` | API key (secret) |
| `Maxio:Subdomain` | Site subdomain; not needed when `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | Handle of the product family to offer |
| `Maxio:BaseUrl` | Optional. Used as is instead of the address derived from the subdomain, e.g. for an EU site or a proxy |

Keep the values in user-secrets, or in the host's secret store; never in `appsettings*.json`:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

User-secrets are only read in the `Development` environment.

### Design

- `SubscriptionService` (ApplicationCore) holds the flow; `MaxioBillingGateway` (Infrastructure) is the only class that uses the Maxio SDK.
- Maxio is the system of record. The only local data is `BillingClaims`: a row whose primary key identifies one customer or subscription create, inserted before the call, so concurrent requests cannot both reach Maxio.
- A create whose connection fails is looked up by its reference before anything is reported. If its outcome stays unknown the claim is kept, and the next attempt settles it.
- The SDK is a project reference into the locally installed `maxio-advanced-billing` plugin (see `Infrastructure.csproj`) and needs the .NET 10 SDK to compile. On another machine, re-point that reference.
