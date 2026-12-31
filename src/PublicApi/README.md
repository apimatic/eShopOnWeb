# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify subscription billing

Run the following PowerShell commands from the repository root. Use the .NET 10 SDK to build the bundled Maxio SDK. PublicApi targets .NET 8. The default project reference points into the installed plugin under `CODEX_HOME`. On other machines and CI, install the same plugin and set `MaxioSdkProject` to the full path of its `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` before building.

1. In a new development environment, import the sandbox settings once. Skip this step if PublicApi user-secrets are already populated.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   The site and key select the sandbox. The SDK has regional server settings and no sandbox switch. Optional `Maxio:BaseUrl` overrides the site URL, including any path prefix. Use a trusted HTTPS address for real credentials. Restart after changing settings.

2. Start PublicApi with the assigned launch profile.

   ```powershell
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In a second PowerShell window, authenticate and inspect available plans. Use the HTTPS port shown by PublicApi if your port allocation differs.

   ```powershell
   $api = 'https://localhost:19423/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body (
       @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json)
   $headers = @{ Authorization = "Bearer $($login.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

4. Choose a returned handle. The first POST creates a real sandbox enrollment with remittance billing. The second POST should return the same subscription ID. Check the account for a single matching record, price in cents, currency, state and next billing date.

   ```powershell
   $handle = Read-Host 'Plan handle'
   $body = @{ productHandle = $handle } | ConvertTo-Json
   1..2 | ForEach-Object {
       (Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body).subscription
   }
   (Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions | ConvertTo-Json -Depth 4
   ```

## Operational notes

- Use a fresh bearer token from PublicApi. The authenticated Identity user ID determines ownership. Only the product handle is read from the body. Missing or unavailable handles return 400.
- Each user can enroll once per plan. Replays return the current Maxio record, including a canceled or expired state. No card is captured. An active subscription does not imply the invoice has been paid.
- A 409 means confirmation is outstanding. Check the account again. An uncertain write stays reserved to prevent duplicates. For a persistent 409, reconcile the claim with Maxio before releasing it. A 422 indicates rejected enrollment. Provider failures use sanitized 502, 503 or 504 responses.
- The Identity migration adds `BillingClaims` for durable duplicate prevention with SQL Server. In-memory mode loses users and claims on restart. The sandbox retains its records, so starting over with a newly seeded user can create a new enrollment.
- For offline verification clear any inherited listener URLs in the test shell with `$env:ASPNETCORE_URLS = $null`, then run `dotnet test eShopOnWeb.sln`. Subscription tests replace the SDK's HTTP handler and use isolated in-memory Identity databases.

