# Subscription API

The three endpoints require a PublicApi bearer token. Plans come from `Maxio:ProductFamilyHandle` and prices are in cents. Enrollment uses remittance: Maxio issues a balance rather than collecting a card. The plans response states the collection method, and subscription responses include the collection method and current balance.

For the local sandbox, the Maxio settings have been loaded into this project's .NET user-secrets. To set them again in PowerShell without placing their values in the repository:

```powershell
dotnet user-secrets set Maxio:ApiKey $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell window:

```powershell
$api = 'https://localhost:18663'
$login = Invoke-RestMethod -Method Post "$api/api/authenticate" -ContentType 'application/json' -Body (@{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($login.token)" }
Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers
Invoke-RestMethod -Method Post "$api/api/subscriptions" -Headers $headers -ContentType 'application/json' -Body '{"planHandle":"eshop-pro"}'
Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers
```

Use a handle returned by the first call for a different catalog. Repeating the POST returns the existing subscription; `202` means Maxio's outcome is still being reconciled. Repeating the request checks Maxio again without resending an unresolved write. An unresolved claim can require operator investigation: inspect Maxio by its reference before any manual repair. Never delete an uncertain claim simply to retry a charge.

The in-memory database is for local use only: it loses claims and users on restart, and the seeded users receive new IDs. Use the existing persistent SQL identity database in production; its migration creates the claims table. The demo seed accounts are now created only in Development or Docker. Existing deployments must remove or secure any demo accounts already seeded.

Production must provide a secret `Auth:JwtSigningKey` of at least 32 UTF-8 bytes and configure the same key on any Web host issuing PublicApi tokens. The old public demo key is used only by the API in Development. Maxio credentials and `Maxio:ProductFamilyHandle` must also be configured. `Maxio:BaseUrl`, when set, overrides the site-derived API base address. A rotated Maxio secret takes effect after restart.

The SDK is referenced from the installed Maxio plugin and is not included in this repository. On a different machine, install the plugin and set the MSBuild property `MaxioSdkProject` to its `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` path when building.
