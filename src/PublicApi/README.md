# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

The subscription API is separate from the basket and checkout API. All three routes require a PublicApi JWT:

- `GET /api/subscription-plans` lists non-archived products from the configured Maxio product family that do not require a payment method. Prices are returned in cents with the site currency and billing interval.
- `POST /api/subscriptions` accepts `{ "planHandle": "..." }` and returns the Maxio subscription's plan, price, state, and next billing date.
- `GET /api/my-subscriptions` lists subscriptions whose Maxio customer reference matches the caller's identity claim.

Maxio settings are read from the `Maxio` configuration section: `ApiKey`, `Subdomain`, `ProductFamilyHandle`, and optional `BaseUrl`. Set the first three from local environment variables with .NET user-secrets; keep the values out of appsettings and source control. When `BaseUrl` is empty, the API address is derived from `Subdomain`; a configured `BaseUrl` is used as the API base address.

For a PowerShell development shell:

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi/PublicApi.csproj
```

An optional override can be configured without source changes as `Maxio:BaseUrl` in user-secrets or through the `Maxio__BaseUrl` environment variable.

The app uses the Maxio customer reference to find or create one Maxio customer per eShop identity. It reserves a durable user/plan enrollment before creating a subscription, checks Maxio for an existing subscription, and returns the same subscription on repeated requests. A reservation that cannot yet be reconciled blocks another create request. SQL Server deployments get the enrollment table from the new CatalogContext migration. The in-memory provider has no durable state across restarts, so the endpoints re-discover matching subscriptions from Maxio after a restart.

The site setting determines the no-card collection mode: `invoice` for statement-based sites and `remittance` for Relationship Invoicing sites. Both avoid automatic card capture. Products requiring a payment method are omitted from the plan list because this API does not collect card data.
