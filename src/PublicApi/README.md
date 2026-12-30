# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Use the .NET 10 SDK to build the plugin's generated project. PublicApi still targets .NET 8. The project reference uses the installed Maxio Advanced Billing plugin. On a different machine or CI runner set the MSBuild property or environment variable `MaxioSdkRoot` to the plugin's absolute `sdk/dotnet` directory before restoring. The repository does not contain a copy of the SDK.

### Local setup

Run these PowerShell commands at the repository root with sandbox credentials available. The secret import is needed only once per development account or after rotation.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi

$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

The sandbox site and API key select the billing account. The SDK's environment options select a hosting region. The default uses US hosting. An optional `Maxio:BaseUrl` replaces the site URL verbatim, including any path prefix. Use HTTPS or loopback HTTP. Restart PublicApi after changing settings.

### Verify from another PowerShell window

Use the HTTPS address printed by PublicApi. The example uses this workspace's assigned port block.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body (
    @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$plan = $plans | Where-Object Name -eq 'Pro Plan' | Select-Object -First 1
if (!$plan) { throw 'Select a returned plan before enrolling.' }
$body = @{ productHandle = $plan.handle } | ConvertTo-Json
$result = Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body
$result.subscription | ConvertTo-Json -Depth 4
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

Repeat the POST with the same handle. A completed enrollment returns the same ID. The account list comes from Maxio. Prices are integer cents and `nextBillingDate` is the next assessment timestamp, which may be null. Enrollment uses remittance collection and does not capture a card or assert that an invoice is paid.

### Operational notes

- The plan list covers unarchived products with handles in the configured family that do not require a card. A caller must select an exact returned handle. The account email and a neutral shopper name supply the customer details because the reference Identity model has no personal name fields.
- The application allows one enrollment per Identity user and handle, including historical enrollments. It does not reactivate a canceled subscription. Use a shared persistent Identity database in deployment. The EF migration adds `BillingClaims` and runs with the existing Identity migrations. In-memory restarts reset the demo users' IDs and claims. Maxio records remain on the site.
- A 409 indicates an in-flight or uncertain enrollment. Check the account list. The background worker only reads Maxio and never repeats a write. Investigate persistent pending claims against provider records before clearing a reservation. A 422 indicates a refusal. Transient provider failures can return 502, 503 or 504.
- For automated tests, clear any inherited `ASPNETCORE_URLS` in the test shell so HTTPS redirection does not interfere with the existing in-process tests. Run `dotnet test eShopOnWeb.sln`. Billing tests replace the named SDK transport and use synthetic settings.

