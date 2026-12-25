# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

The subscription endpoints are part of PublicApi and require its JWT bearer token:

- **GET /api/subscription-plans** lists active products from the configured Maxio product family. Prices are returned in cents with their billing interval.
- **POST /api/subscriptions** accepts a JSON body such as {"productHandle":"..."}. It creates or reuses the caller's Maxio customer and subscription.
- **GET /api/my-subscriptions** returns subscriptions belonging to the caller's Maxio customer, including price, state, currency, and next billing date.

Maxio is the billing system of record. Customer and subscription references are stable hashes derived from the eShop user ID; repeated requests look up those references before creating resources. Site-scoped mappings are stored in the Identity database. The no-card sign-up path requests the spec-defined remittance collection method; plans marked as requiring a payment method cannot be subscribed through this flow.

When UseOnlyInMemoryDatabase is enabled, Identity users and mappings reset when PublicApi restarts. SQL-backed deployments persist these mappings with the included Identity migration.

### Local sandbox setup

Set the provided environment values in .NET user-secrets for PublicApi. These commands store values outside the repository:

```powershell
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi/PublicApi.csproj
```

Maxio:BaseUrl is an optional HTTPS override. Set it in user-secrets or through the Maxio__BaseUrl environment key; when omitted, PublicApi builds its base address from the subdomain and the OpenAPI server template (US by default; set MAXIO_ENVIRONMENT=EU for the EU server). The API key, subdomain, and family handle are never stored in appsettings.

For this sample's in-memory setup, trust the development certificate and start PublicApi:

```powershell
$env:UseOnlyInMemoryDatabase = "true"
$env:DOTNET_ROLL_FORWARD = "Major"
dotnet dev-certs https --trust
dotnet run --project src/PublicApi/PublicApi.csproj --launch-profile PublicApi
```

Authenticate with the sample user using POST https://localhost:58183/api/authenticate and the existing eShop sample credentials. Send the returned token as Authorization: Bearer <token> to all three routes. First call the plans endpoint, then post one returned productHandle, and finally fetch my-subscriptions. The sample user's seeded login is demouser@microsoft.com; its development password is the AuthorizationConstants.DEFAULT_PASSWORD value in ApplicationCore.

