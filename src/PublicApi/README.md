# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify subscriptions against the Maxio sandbox

The build uses the .NET 10 SDK and the SDK project bundled with the Maxio Advanced Billing plugin. If the plugin is installed in a different location, set the `MaxioSdkProject` MSBuild property or environment variable to the installed `MaxioAdvancedBilling.csproj`.

1. Load the sandbox environment variables into PublicApi's local user-secrets store. This has already been done on the development machine.

   ```powershell
   @{
     'Maxio:ApiKey'              = $env:MAXIO_API_KEY
     'Maxio:Subdomain'          = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   An optional `Maxio:BaseUrl` replaces the derived site address. Set it in user-secrets or deployment configuration when using a different API base address.

2. Start PublicApi using the HTTPS address in its launch profile. Keep the process running through the verification so the in-memory Identity account stays the same.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In another PowerShell session, get a JWT and list the available plans.

   ```powershell
   $profile = (Get-Content src/PublicApi/Properties/launchSettings.json -Raw | ConvertFrom-Json).profiles.PublicApi
   $api = ($profile.applicationUrl -split ';' | Where-Object { $_ -like 'https://*' }) + '/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' `
     -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   ```

4. Subscribe with a handle from the response. The first successful enrollment returns HTTP 201. Repeating the same request returns HTTP 200 with the same subscription ID. Use `basic-plan` to exercise the alternate plan.

   ```powershell
   $enrollment = @{
     Uri         = "$api/subscriptions"
     Method      = 'Post'
     Headers     = $headers
     ContentType = 'application/json'
     Body        = '{"planHandle":"eshop-pro"}'
   }
   Invoke-RestMethod @enrollment
   Invoke-RestMethod @enrollment
   ```

5. Confirm the account shows the subscription ID, plan, recurring price in cents, currency, state, and next billing date. A second shopper uses their own bearer token and sees their own records.

   ```powershell
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
   ```

Cardless plans use the site's invoice collection mode. Each shopper can enroll once per plan. Maxio supplies the current state and next billing date. During provider processing, the next billing date can be empty. If a write's result is unknown, the API returns HTTP 503 with `Retry-After`. Retrying the same plan checks Maxio for the existing result.

For a persistent deployment, use the existing SQL Server databases and apply the catalog migration that creates `BillingWriteClaims`. A Production host with billing configured requires a private `Jwt:SigningKey` supplied through deployment secrets. A claim whose outcome remains unknown can be reviewed by its reference and timestamp. Release it only after Maxio confirms that the original write did not take effect.

