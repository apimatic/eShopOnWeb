# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions

PublicApi uses the .NET SDK bundled with the Maxio Advanced Billing plugin. Build with the .NET 10 SDK. If your plugin is installed elsewhere, set the `MaxioSdkRoot` environment variable to its `sdk/dotnet` directory before restore, build or test. CI needs that project too.

### Sandbox setup

Run from the repository root in PowerShell. Use the sandbox site and credentials only. The SDK defaults to US hosting. For another API address, set `Maxio:BaseUrl` through user-secrets or `Maxio__BaseUrl` in configuration. It replaces the entire site address, including any path prefix. Use HTTPS for credentials. Restart after configuration or secret changes.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In a second PowerShell session, use the HTTPS URL printed by PublicApi. Choose any returned handle. This example creates a real sandbox enrollment.

```powershell
$api = 'https://localhost:18803/api'
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
(Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

### Behavior

- All three routes require a bearer token. Sign in again after upgrading to get the Identity user ID claim. Only the product handle is accepted on enrollment.
- The catalog lists unarchived plans with handles that support cardless enrollment. Maxio supplies prices in cents and the billing interval. Enrollment uses remittance collection. Customer records use the account email and the display name “eShop Shopper” because the reference Identity model has no name fields.
- The first enrollment returns 201. Repeating a selection returns 200 with the existing subscription, including its current state. Other handles may be enrolled separately. The next billing date is the next assessment time, falling back to the period end. It can be null when Maxio has no scheduled date.
- A 202 means confirmation is outstanding. Check the account endpoint. The server rechecks Maxio on each request and retains unresolved write claims to prevent duplicate billing. If a claim remains unresolved, verify the customer reference and subscription history in Maxio before an operator clears the corresponding pending claim. Never clear an in-flight claim.
- SQL Server stores write reservations and provider IDs in the Identity database through the AddBillingClaims migration. In-memory mode loses local claims and generates fresh demo user IDs on restart. Sandbox enrollments remain in Maxio. Use the same running host for the whole check.
- Before live use, secure the reference app's JWT signing key, disable its demo logins and use a shared persistent Identity database. No card information goes through these routes.

