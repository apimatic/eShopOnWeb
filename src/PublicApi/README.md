# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses the .NET SDK included with the Maxio Advanced Billing plugin. Build with the .NET 10 SDK and run with ASP.NET Core 8. The project references the SDK at its installed location under `CODEX_HOME`. On another machine or CI runner, install the plugin and set the `MaxioSdkRoot` environment variable to its absolute `sdk/dotnet` directory before restoring.

### Configure a sandbox

Run from the repository root in PowerShell with the sandbox variables available. The development host reads these settings from PublicApi's user secrets. Explicit section settings take precedence over the three environment defaults.

```powershell
@{
    'Maxio:ApiKey'              = $env:MAXIO_API_KEY
    'Maxio:Subdomain'           = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

Leave `Maxio:BaseUrl` unset to use the configured site. An override replaces the entire SDK base URL, including any path prefix. Use only a trusted HTTPS destination or a loopback HTTP test server, since it receives the API credentials. Restart after changing settings. The site and key determine whether requests reach a sandbox.

### Verify with PowerShell

1. Run the API using its HTTPS launch profile.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In a second terminal, authenticate and inspect the plans. Use the HTTPS port printed by PublicApi if the assigned block changes.

   ```powershell
   $api = 'https://localhost:18883/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json `
       -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $auth = @{ Authorization = "Bearer $($login.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $auth).plans
   $plans | Format-Table
   ```

3. Select a returned handle. The first POST creates a real sandbox enrollment billed by invoice. Repeating it for the same user and plan returns the existing subscription.

   ```powershell
   $handle = Read-Host 'Plan handle'
   $body = @{ productHandle = $handle } | ConvertTo-Json
   1..2 | ForEach-Object {
       (Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $auth `
           -ContentType application/json -Body $body).subscription | ConvertTo-Json
   }
   (Invoke-RestMethod "$api/my-subscriptions" -Headers $auth).subscriptions | ConvertTo-Json
   ```

   Compare the IDs, price in cents, billing interval, state and next billing date. The date can be null when Maxio has no next assessment. In-memory Identity creates fresh demo user IDs on restart, so perform the comparison in one run.

### Operational notes

- All three routes require a bearer token issued with the Identity user ID. Only `productHandle` is accepted in the POST body. The customer email comes from Identity. The profile has no name fields, so Maxio receives the display name **eShop Shopper**.
- A plan must be in the configured family, unarchived and available without a required card. Enrollment uses remittance. An active subscription does not imply payment. Replaying a canceled plan returns its current state. Reactivation is outside this flow.
- SQL deployments use the Identity migration `AddBillingClaims`. A primary key reserves each provider write. A null provider ID marks an in-flight or unresolved write. On a lost response the service checks Maxio, and subsequent account reads and POSTs reconcile pending rows. HTTP 409 means confirmation is pending. If it persists, verify provider state before releasing any reservation. A timeout alone cannot prove that a write failed.
- Run the offline suite with `$env:ASPNETCORE_URLS = $null` and `dotnet test eShopOnWeb.sln` in a separate shell. The test host uses a fake SDK transport. An inherited HTTPS binding can redirect test requests and strip their bearer headers.

