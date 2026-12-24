# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi reads the catalog and each shopper's current subscriptions from Maxio Advanced Billing. No billing tables, local price list, or changes to basket checkout are required. This is recurring **invoice billing** (remittance), not automatic card capture. An active subscription does not mean an invoice was paid.

### Development setup

From the repository root, with the sandbox environment variables present, use PowerShell to populate the PublicApi user-secrets store (once per site). Do not put values into tracked settings or launch profiles.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

The three environment variables also work as fallbacks when their section keys are absent. Optional `Maxio:BaseUrl` overrides the derived site URL, including any path prefix (HTTPS, or HTTP on loopback for testing). In non-production environments the integration checks the site's `test` flag before accessing billing data. `MAXIO_ENVIRONMENT` is not a substitute for this check. Use fresh bearer tokens issued by PublicApi, not the storefront cookie.

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell terminal, use the assigned HTTPS port (or the PublicApi HTTPS URL printed at startup):

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body (@{
  username = 'demouser@microsoft.com'; password = 'Pass@word1'
} | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$handle = Read-Host 'Enter an available productHandle'
$body = @{ productHandle = $handle } | ConvertTo-Json
Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

- Choose an available plan by handle. POST accepts **only** `productHandle`. The bearer identity determines the user ID and Identity supplies the customer email. The sample has no name fields, so new customers use the display name “eShop Shopper”.
- A new enrollment returns `201`; repeating the request returns `200` and the same ID. Inspect `subscription.plan` (integer cents, currency, interval), `state` and `nextBillingAt` (nullable, includes timezone). The account list is scoped to that customer and configured family, including historical subscriptions.
- Maxio's [customer reference](https://ahshaikh.mintlify.app/api-reference/customers/read-customer-by-reference) links the Identity ID to the customer. In-memory seed users have stable IDs; other in-memory data is lost on restart. Do not share a billing site between unrelated identity stores.
- Existing enrollments block duplicate purchases of the same handle unless expired, canceled or failed to create. [Duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) protects simultaneous writes across hosts for 60 minutes, including when an earlier response was lost. On an unconfirmed write (`409` or `5xx`), read `my-subscriptions` before retrying. A rapid re-enrollment after cancellation may have to wait out that window.
- The client allows four concurrent calls per process and pauses two minutes after throttling. Budget concurrency across replicas when scaling. Replace the reference application's development credentials and signing key before any production deployment.

`dotnet test tests/PublicApiIntegrationTests` runs the subscription tests against a local HTTP handler with a synthetic catalog, without contacting the sandbox.

