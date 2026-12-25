# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The API uses the installed Maxio Advanced Billing plugin's generated SDK. Its project reference defaults to the plugin location alongside this workspace. On another machine set the MSBuild property `MaxioSdkProject` to that plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`; the SDK is not published on NuGet. The .NET 10 SDK can build the .NET 8 application.

From the repository root in PowerShell, provision the sandbox values and a shared JWT signing key outside the repository:

```powershell
dotnet user-secrets set Maxio:ApiKey $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
$jwtKey = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
dotnet user-secrets set Jwt:SigningKey $jwtKey --project src/PublicApi
dotnet user-secrets set Jwt:SigningKey $jwtKey --project src/Web
```

For deployments, supply `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle` and `Jwt:SigningKey` through configuration (environment variables use double underscores). The API and Web must share the JWT key. `Maxio:BaseUrl` optionally overrides the SDK's site URL verbatim. Credentials and settings are captured at startup; restart after rotation. This implementation uses remittance collection for Relationship Invoicing sites and does not capture payment details. Configure the sandbox site, not a live site, for development.

To run locally without SQL Server:

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell window, use the HTTPS URL in `src/PublicApi/Properties/launchSettings.json`. With the assigned port block on this machine:

```powershell
$base = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)"
$auth = Invoke-RestMethod "$base/api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($auth.token)" }
Invoke-RestMethod "$base/api/subscription-plans" -Headers $headers
Invoke-RestMethod "$base/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
Invoke-RestMethod "$base/api/my-subscriptions" -Headers $headers
```

Use a handle returned by the plan endpoint. Repeating a subscription request for the same user and plan returns the existing subscription. A concurrent or uncertain request may return HTTP 202 while its provider reference is reconciled; repeat the request to check it. If it stays pending, investigate the provider record and claim before any manual repair; deleting a claim without resolving the provider outcome risks a duplicate. SQL deployments need the included Catalog migration and a shared persistent database for claims. The in-memory provider loses identities and claims on restart and is for local testing only.

