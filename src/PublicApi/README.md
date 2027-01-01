# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions

The subscription endpoints use Maxio Advanced Billing as the source of truth and do not affect basket checkout. Configure `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` via user-secrets or environment configuration. `Maxio:BaseUrl` optionally replaces the derived site URL and may include a path; use HTTPS when sending real credentials. If the section values are absent, the app reads `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY`, respectively.

For this sandbox, load the environment variables into user-secrets (outside the repository):

```powershell
dotnet user-secrets set 'Maxio:ApiKey' "$env:MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' "$env:MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$env:MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Run PublicApi with the development profile and in-memory database:

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell window, use the HTTPS URL shown at startup. This example uses the development-only seeded account:

```powershell
$base = 'https://localhost:22023'
$login = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
$token = (Invoke-RestMethod "$base/api/authenticate" -Method Post -ContentType 'application/json' -Body $login).token
$headers = @{ Authorization = "Bearer $token" }
$plans = Invoke-RestMethod "$base/api/subscription-plans" -Headers $headers
$plans | Format-Table
$body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
Invoke-RestMethod "$base/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
Invoke-RestMethod "$base/api/my-subscriptions" -Headers $headers
```

Repeat the POST to retrieve the same subscription. Plans are read from the configured family; select another returned handle when using a different catalog. Signup uses remittance or invoice collection according to the site's invoicing architecture. It does not collect a card or automatically collect payment; payment must be arranged separately. Prices use the site's primary currency.

Each user and plan has a durable enrollment claim. A second concurrent request may return 409 while creation is in progress; retry to reconcile with Maxio. If an outcome remains unknown, the claim is retained to prevent another charge. An operator must check the claim's `Reference` in Maxio and resolve the result before removing a failed claim or allowing a new attempt. The in-memory database loses claims and user IDs on restart; use the existing SQL Server identity database and migrations for persistent deployments and all instances must share it.

Outside Development, configure a private `Jwt:Key` of at least 32 bytes on both hosts if both issue API tokens. The sample signing key and seeded demo users are development-only; remove any demo accounts already present in a persistent database. User-secrets are loaded automatically in Development.

Maxio references: [authentication](https://ahshaikh.mintlify.app/introduction/authentication), [products](https://ahshaikh.mintlify.app/api-reference/product-families/list-products-for-product-family), [customers](https://ahshaikh.mintlify.app/api-reference/customers/create-customer), [subscriptions](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription), and [duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention).

