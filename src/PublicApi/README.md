# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions

The subscription endpoints use Maxio Advanced Billing independently of basket checkout. Configure these settings through a secret store or environment configuration:

| Setting | Purpose |
| --- | --- |
| `Maxio:ApiKey` | API key (`MAXIO_API_KEY`) |
| `Maxio:Subdomain` | Site subdomain (`MAXIO_SITE_SUBDOMAIN`) |
| `Maxio:ProductFamilyHandle` | Catalog family (`MAXIO_DEFAULT_PRODUCT_FAMILY`) |
| `Maxio:BaseUrl` | Optional API base URL override; otherwise the site subdomain is used |
| `Jwt:SigningKey` | At least 32 bytes of random signing material, shared by PublicApi and Web |

For this sandbox, the Maxio settings and a shared JWT key have been loaded into .NET user-secrets. To set them up on another machine, use the following PowerShell from the repository root. `MAXIO_ENVIRONMENT` is a region selector, not proof that a site is a sandbox; confirm the site's `test` flag before running tests. A `Maxio:BaseUrl` override may be supplied through user-secrets or `Maxio__BaseUrl`; it must use HTTPS except for loopback test servers.

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
$signingKey = [Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(48))
dotnet user-secrets set 'Jwt:SigningKey' $signingKey --project src/PublicApi
dotnet user-secrets set 'Jwt:SigningKey' $signingKey --project src/Web
```

To verify the sandbox flow:

1. Start PublicApi from the repository root:

   ```powershell
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another PowerShell window, obtain a bearer token and list plans:

   ```powershell
   $api = 'https://localhost:21823/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   ```

3. Subscribe and inspect the account. The request explicitly accepts invoice billing: Maxio creates invoices and does not automatically collect a payment. Replace the plan handle with another returned handle to choose another plan.

   ```powershell
   $body = '{"planHandle":"eshop-pro","firstName":"Demo","lastName":"Shopper","acceptInvoiceBilling":true}'
   Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
   ```

   The Pro response should show 29900 cents, USD, an active state, and the next billing date. Repeating the POST returns the same subscription. A concurrent request may return `202` with an operation ID while the first request completes; retry it to retrieve the result. `basic-plan` is the seeded alternate. The account uses the PublicApi token and identity database, not the storefront cookie.

Plans and subscription amounts use the Maxio site's primary currency. Signup uses the product's default price point, exposes trial and initial-charge information in the plan list, and uses `remittance` on relationship-invoicing sites or `invoice` on legacy sites. Card collection and products that require a payment profile are not supported by this flow. The list is restricted to the configured family.

For durable operation, run both hosts against the same persistent Identity SQL Server database and configure the same `Jwt:SigningKey` on both. The Identity migration adds `SubscriptionEnrollments`. Fresh production databases do not receive the demo users; remove or secure any existing demo accounts before deployment. The in-memory provider is for local testing only: it loses identities and enrollment reservations on restart.

The unique reservation permits one enrollment per user, site URL, family and plan. It remains after cancellation, so re-enrollment requires an explicit support process. Preserve the same configured site URL across instances. If a POST outcome is uncertain, the reservation is retained and retries only look up its Maxio subscription reference; they never blindly resubmit, even after Maxio's 60-minute uniqueness-token window. If `202` persists, support should use the operation ID to reconcile the request in Maxio, including any in-flight or failed signup, before considering removal of the corresponding reservation. Deleting a reservation without establishing the outcome can create duplicate billing.

Maxio API references: [authentication](https://ahshaikh.mintlify.app/introduction/authentication), [products in a family](https://ahshaikh.mintlify.app/api-reference/product-families/list-products-for-product-family), [subscription creation](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription), [duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention), and [subscription lookup](https://ahshaikh.mintlify.app/api-reference/subscriptions/find-subscription).

