# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Maxio Advanced Billing subscriptions

The JWT-protected subscription API is additive to the basket and order flow:

- `GET /api/subscription-plans` lists active products from the configured Maxio product family, with price and currency.
- `POST /api/subscriptions` accepts `{ "planHandle": "eshop-pro" }` and creates or returns the caller's subscription.
- `GET /api/my-subscriptions` reads the caller's subscriptions from Maxio.

Configure the PublicApi `Maxio` section with `ApiKey`, `Subdomain`, and `ProductFamilyHandle`. `BaseUrl` is optional; when supplied, it overrides the derived Maxio API address. The default address uses `MAXIO_ENVIRONMENT` (`US` or `EU`) and the configured subdomain. The PublicApi project has a user-secrets ID, so local values belong in .NET user-secrets rather than repository files. For example, in PowerShell:

```powershell
$project = "src/PublicApi/PublicApi.csproj"
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project $project
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project $project
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project $project
dotnet user-secrets set "MAXIO_ENVIRONMENT" $env:MAXIO_ENVIRONMENT --project $project
```

If `Maxio:BaseUrl` is set, it must be an absolute HTTPS API base address. Maxio API calls use HTTP Basic authentication with the API key as the username and `x` as the password. The subscription request uses Maxio's `remittance` collection method, which issues an invoice without attempting payment; no card data is collected.

Subscription creation is idempotent per authenticated user and plan. A stable customer reference prevents duplicate Maxio customers, and a unique local reservation plus a stable Maxio subscription reference prevents repeated clicks from creating duplicate subscriptions. SQL-backed runs apply the enrollment table migration through the existing identity database seeding path. With `UseOnlyInMemoryDatabase=true`, the mapping lasts only for the current API process.

The current eShopOnWeb identity profile stores an email address but no billing name. When Maxio requires a customer name for a new customer, the integration uses the email local part as `first_name` and `Customer` as `last_name`.
