# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Recurring plans, next to and independent of the one-time basket/checkout flow. Maxio is the system of record.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans of the configured product family |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe the signed-in user. `201` created, `200` already subscribed, `202` not confirmed yet (repeat the request) |
| `GET /api/my-subscriptions` | The signed-in user's subscriptions, read live from Maxio |

All three need a bearer token from `POST /api/authenticate`; the user is taken from the token only.

### Configuration

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key. **Secret**: user-secrets, environment variable or vault only |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site name (`acme` for `acme.chargify.com`) |
| `Maxio:ProductFamilyHandle` | yes | Family whose products are offered as plans |
| `Maxio:BaseUrl` | no | Used as the API base address as given. Needed for EU sites, proxies and mocks |

The application does not start when a required key is missing. A changed key takes effect after a restart.

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

### Building

The Maxio .NET SDK is not on NuGet; it is compiled from the source inside the `maxio-advanced-billing` plugin, which
needs the .NET 10 SDK. If the plugin is not at the path in `Infrastructure.csproj`, set the `MaxioSdkProject`
environment variable to the full path of its `MaxioAdvancedBilling.csproj`.

### How duplicates are prevented

Before anything is created at Maxio, a row is inserted in `BillingClaims` whose primary key is derived from the user
and plan; only one of several concurrent requests can insert it (`BillingWriteGuard`). Creates are sent once. If the
response is lost, the record is looked up at Maxio by its reference, and if that fails too the claim is kept as
*Unknown* and settled by a later request.
