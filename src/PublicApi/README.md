# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The API uses the Maxio Advanced Billing SDK shipped with the installed plugin. The project reference defaults to the plugin path in this environment; set the MSBuild property `MaxioSdkProject` to that SDK's `src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` when the plugin is installed elsewhere. CI needs the plugin too. No SDK source is copied into this repository.

For local development, configure PublicApi user-secrets from your sandbox environment (PowerShell):

```powershell
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
$jwtKey = [Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(48))
dotnet user-secrets set "Jwt:SigningKey" $jwtKey --project src/PublicApi
```

`Maxio:BaseUrl` is optional; when set it overrides the SDK's US site URL verbatim. Use a sandbox site and credentials. The SDK has no sandbox environment selector. In production provide these settings through a secret provider, set a unique high-entropy `Jwt:SigningKey` shared by all API instances, and use a persistent shared SQL database. Restart the API after rotating credentials. The migration creates the billing claims table. The reference application seeds demo accounts with a public password; disable that seeding and provision real accounts before deployment. Existing JWTs need to be reissued with the new signing key and user ID claim.

Run and verify from the repository root:

```powershell
$env:UseOnlyInMemoryDatabase = "true"
$env:DOTNET_ROLL_FORWARD = "Major"
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell terminal (the certificate bypass is for local development only):

```powershell
$auth = Invoke-RestMethod -SkipCertificateCheck -Method Post https://localhost:18103/api/authenticate -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($auth.token)" }
Invoke-RestMethod -SkipCertificateCheck https://localhost:18103/api/subscription-plans -Headers $headers
Invoke-RestMethod -SkipCertificateCheck -Method Post https://localhost:18103/api/subscriptions -Headers $headers -ContentType application/json -Body '{"planHandle":"eshop-pro"}'
Invoke-RestMethod -SkipCertificateCheck https://localhost:18103/api/my-subscriptions -Headers $headers
```

Choose a handle returned by the plans endpoint. Repeating enrollment for the same user and plan returns the existing subscription. These card-free subscriptions use **remittance** collection: an active subscription does not mean its invoice has been paid. Sites must support that collection method. A `202 pending` means the outcome is unknown or another request is in progress; a later identical request checks Maxio again without sending the write twice. If it remains pending, an operator must reconcile the stored claim reference with Maxio before taking action. The API does not automatically retry unknown writes. A claim remains associated with the plan even if the subscription is canceled; reactivation or replacement is outside this flow.

The in-memory database is for local testing only: restarting it loses claims and regenerates seeded user IDs, so it cannot provide cross-restart duplicate protection or reconnect those demo users to previous Maxio customers. Persist both Identity and catalog databases in production. The SDK project reference is machine-local and must be configured on every build machine.

