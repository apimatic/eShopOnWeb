# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing for catalog prices, customers and enrollments. The storefront basket and order flow are independent. Use a test site with Relationship Invoicing enabled. Enrollment creates recurring **remittance invoices** for manual payment. It does not capture a card or confirm payment.

### Local setup

Run these commands from the repository root in PowerShell with the sandbox environment variables set. The first command stores settings outside the clone. You can skip it if the secrets are already loaded.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi

$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

The three environment variables also serve as fallbacks when the corresponding section keys are absent. The optional `Maxio:BaseUrl` overrides the subdomain-derived API address, including any path prefix. Use a trusted HTTPS endpoint because it receives the API key. In deployments, use a secret store and a private JWT signing key in place of the reference app's sample signing key.

### Verify with PowerShell

In a second terminal, authenticate with PublicApi and inspect the plans. Use the HTTPS address printed at startup if the port block differs.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$credentials = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $credentials
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
```

Select a handle from the list and submit twice. A first enrollment returns HTTP 201. Repeating the same selection returns HTTP 200 with the same subscription ID. The account view should show one entry for that plan.

```powershell
$body = @{ productHandle = Read-Host 'Plan handle' } | ConvertTo-Json
1..2 | ForEach-Object {
    $result = Invoke-WebRequest "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body
    $result.StatusCode
    $result.Content
}
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

Run `dotnet test tests/PublicApiIntegrationTests` for offline tests with an in-process Maxio HTTP handler.

### Contract and behavior

* All three endpoints require bearer authentication. Use a fresh token from `POST /api/authenticate` with the Identity user ID claim. The only accepted enrollment field is `productHandle`. Archived, card-required and out-of-family products are unavailable.
* Maxio customer references use the Identity ID. The two in-memory sample accounts have stable IDs across restarts. Other in-memory users still disappear when the host stops. Since Identity only stores an email, the required customer name defaults to “eShop Shopper”.
* Each shopper can enroll once per product handle. The service serializes concurrent attempts per shopper, supplies a deterministic subscription reference, and checks Maxio again on write conflicts. An existing subscription is returned in its current state, including canceled or expired states. A different handle creates a separate enrollment. This API does not switch plans or reactivate subscriptions.
* Prices are integer cents with a currency and billing interval. The account view prefers the subscribed price over the current catalog price. The next billing date is Maxio's next assessment, falling back to the period end for active subscriptions. It can be null.
* Invalid input returns 400, unavailable plans return 404, and rejected enrollments return 422. For 502, 503 or 504, check the account view and retry the same handle. The service never blindly retries a write.

The wire contract follows Maxio's [official .NET SDK](https://github.com/maxio-com/ab-dotnet-sdk/tree/11.0.0) for [sites](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/controllers/sites.md), [products by family](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/controllers/product-families.md), [customer lookup, creation and subscription listing](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/controllers/customers.md), and [subscription creation](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/controllers/subscriptions.md). Maxio also documents [site-wide subscription reference uniqueness](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions).

