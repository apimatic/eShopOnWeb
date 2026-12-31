# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi exposes JWT-authenticated Maxio Advanced Billing subscription endpoints:

- `GET /api/subscription-plans` returns active plans from the configured product family. The response includes `isTruncated` and `nextPage` if the bounded catalog read reaches its page cap.
- `POST /api/subscriptions` accepts `{ "productHandle": "eshop-pro" }`. The account identity comes from the JWT; the server resolves the eShopOnWeb user and creates or reuses their Maxio customer. It uses invoice collection for plans that do not require a payment method. A repeat request for a user and plan returns the existing subscription.
- `GET /api/my-subscriptions` returns Maxio-confirmed plan, price, state, and next billing date for the signed-in user's subscriptions.

Configure the `Maxio` section with `ApiKey`, `Subdomain`, and `ProductFamilyHandle`. `BaseUrl` is optional; when set, it is passed through as the SDK's API base URL. Local development should keep these values in .NET user-secrets. In PowerShell, load the provided environment variables without putting their values in the repository:

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi/PublicApi.csproj
```

Set `Maxio:BaseUrl` as a user-secret only when an API base URL override is needed.

The integration references the Maxio Advanced Billing SDK source shipped with the `maxio-advanced-billing` plugin. A developer or CI machine needs that plugin installed and must point the PublicApi project reference at its SDK project.

Subscription claims use the existing Identity user-token primary key to stop a duplicate create before it reaches Maxio. If a create call has an unknown outcome, PublicApi keeps the claim pending and reconciles it against Maxio by stable reference. With `UseOnlyInMemoryDatabase=true`, those claims disappear when the process restarts.

