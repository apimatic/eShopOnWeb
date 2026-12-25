# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

The JWT protected subscription endpoints read active products from the configured Maxio product family:

- `GET /api/subscription-plans`
- `POST /api/subscriptions` with `{ "planHandle": "<handle from the plan list>" }`
- `GET /api/my-subscriptions`

The endpoints use the account in the bearer token. Maxio customer references are the eShopOnWeb user IDs, and each user/plan pair uses a stable subscription reference so retries return the existing Maxio subscription. The response price fields are in the integer cents format returned by Advanced Billing. New subscriptions use Maxio's `remittance` collection method so signup does not require card details or card capture.

Configure the `Maxio` section in PublicApi user-secrets or another .NET configuration provider with `ApiKey`, `Subdomain`, and `ProductFamilyHandle`. `BaseUrl` is optional; when omitted, PublicApi uses the OpenAPI specification's default US server template, `https://{Subdomain}.chargify.com/`. Do not commit API key values.

On PowerShell, load the provided environment variables into user-secrets with:

```powershell
dotnet user-secrets set "Maxio:ApiKey" "$env:MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$env:MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$env:MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

Run PublicApi with `ASPNETCORE_ENVIRONMENT=Development` so .NET loads user-secrets. Local development can set `UseOnlyInMemoryDatabase=true`; its seeded eShopOnWeb accounts are recreated after a restart.

