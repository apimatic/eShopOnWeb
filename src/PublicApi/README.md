# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi reads products, customers, and subscriptions from Maxio Advanced Billing. The billing catalog is the configured product family. It offers unarchived plans that allow enrollment without a card. New enrollments use Maxio remittance on relationship-invoicing sites and invoice collection on legacy sites. Maxio records the balance and renewal schedule, and the API returns the enrollment confirmation to the shopper.

The bundled .NET SDK from the `maxio-advanced-billing` plugin requires a .NET 10 SDK to build. PublicApi still targets .NET 8. If your plugin lives elsewhere, set the `MaxioSdkProject` MSBuild property or environment variable to the absolute path of the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`.

### Verify in the sandbox

1. Load the sandbox settings into PublicApi's Development secrets. Run these commands from the repository root in PowerShell.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In a second PowerShell window, use PublicApi's HTTPS launch URL and obtain a bearer token for the seeded shopper.

   ```powershell
   $profile = (Get-Content src/PublicApi/Properties/launchSettings.json -Raw | ConvertFrom-Json).profiles.PublicApi
   $api = ($profile.applicationUrl -split ';')[0]
   $credentials = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
   $login = Invoke-RestMethod "$api/api/authenticate" -Method Post -ContentType application/json -Body $credentials
   $headers = @{ Authorization = "Bearer $($login.token)" }
   ```

3. List plans, choose a handle and enroll. Repeat the POST and confirm that both calls return the same subscription ID. A new enrollment returns HTTP 201 and a replay returns HTTP 200.

   ```powershell
   (Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers).plans
   $plan = @{ planHandle = 'eshop-pro' } | ConvertTo-Json
   Invoke-RestMethod "$api/api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $plan
   Invoke-RestMethod "$api/api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $plan
   ```

4. Confirm the plan, recurring price in cents, currency, state, and next billing date in the shopper's account.

   ```powershell
   (Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers).subscriptions
   ```

### Deployment

Load the same `Maxio:` configuration keys from the deployment's secret provider. Set the optional `Maxio:BaseUrl` when a gateway or a different Maxio host is required. PublicApi passes it directly to the SDK. Restart PublicApi after rotating credentials. Set `Jwt:SigningKey` to a deployment-specific secret of at least 32 bytes for billing outside Development. Replace the reference app's seeded demo credentials before using it with real shoppers.

SQL deployments use the `BillingWriteClaims` table in the existing catalog database. PublicApi applies catalog migrations during startup. Claims prevent duplicate creates across API instances and store the provider ID after confirmation. If a create loses its response, PublicApi checks Maxio using the same reference. A later POST can confirm a record that becomes visible afterward. An unresolved claim blocks another create for that reference. If a claim needs manual recovery, verify the outcome in Maxio before releasing it.

In-memory runs recreate Identity accounts and billing claims on restart. Use the same running API instance when verifying replay and account visibility.

