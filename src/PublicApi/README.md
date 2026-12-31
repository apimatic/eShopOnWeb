# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses the Maxio Advanced Billing SDK included in the installed plugin. Its project reference defaults to the plugin location beside this checkout; elsewhere, pass `-p:MaxioSdkPath=<absolute-path-to-MaxioAdvancedBilling.csproj>` to `dotnet build`. The SDK must be installed on build machines; it is not included in this repository.

For this sandbox, from the repository root in PowerShell:

1. Store the supplied sandbox configuration outside the repository:

   ```powershell
   dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
   ```

   `Maxio:BaseUrl` is an optional absolute API base-address override. The SDK has no separate sandbox environment: the configured site selects the sandbox. Restart after rotating settings.

2. Start PublicApi in a terminal:

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In another terminal, authenticate and browse the configured family:

   ```powershell
   $url = 'https://localhost:19143'
   $auth = Invoke-RestMethod "$url/api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($auth.token)" }
   Invoke-RestMethod "$url/api/subscription-plans" -Headers $headers
   ```

4. Subscribe using a returned handle, then inspect the account:

   ```powershell
   Invoke-RestMethod "$url/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
   Invoke-RestMethod "$url/api/my-subscriptions" -Headers $headers
   ```

Enrollment uses remittance collection, so a successful signup can create an invoice without a stored payment method; it does not mean the invoice is paid. Repeating the same plan request returns the existing subscription. Concurrent or uncertain requests can return 409 while reconciliation runs. A `truncated` plan list must not be used for enrollment.

The application stores write claims in the Identity database and reads subscription state from Maxio. SQL Server deployments apply the included Identity migration. In-memory mode loses users and claims on restart, so its seeded user gets a new ID and prior sandbox subscriptions will not appear under that new identity. Unresolved writes remain claimed and are checked by the background reconciler; a provider lookup that finds nothing is not proof that the write did not occur. Investigate unresolved claims before any manual reset.

The reference application's existing JWT signing key and seeded demo credentials are development defaults and must be replaced for a production deployment.

