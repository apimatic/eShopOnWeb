# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscriptions

1. From the repository root, load the sandbox credentials into the PublicApi development secret store if needed.

   ```powershell
   dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
   ```

2. Check the HTTPS development certificate and run PublicApi on its assigned launch-profile port.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In a second terminal, sign in as the seeded shopper, browse plans, enroll, and read the account. The commands use the HTTPS URL from the launch profile.

   ```powershell
   $profile = (Get-Content src/PublicApi/Properties/launchSettings.json -Raw | ConvertFrom-Json).profiles.PublicApi
   $api = $profile.applicationUrl.Split(';')[0]
   $auth = Invoke-RestMethod "$api/api/authenticate" -Method Post -ContentType 'application/json' `
       -Body (@{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json)
   $headers = @{ Authorization = "Bearer $($auth.token)" }

   (Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers).plans | Format-Table
   $body = @{ planHandle = 'eshop-pro' } | ConvertTo-Json
   $first = Invoke-WebRequest "$api/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
   $repeat = Invoke-WebRequest "$api/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
   $first.StatusCode, $repeat.StatusCode
   ($first.Content | ConvertFrom-Json).subscription
   ($repeat.Content | ConvertFrom-Json).subscription.id
   (Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers).subscriptions | Format-Table
   ```

   A fresh enrollment returns HTTP `201`. A repeat returns HTTP `200` with the same subscription ID, including when Maxio still holds the enrollment from an earlier request. The account shows the plan, recurring price in cents, currency, state, and next assessment time (`nextBillingAt`). Choose `basic-plan` to try the alternate plan.

PublicApi resolves plans by handle and enrolls eligible plans using Maxio invoice billing. Maxio holds the customer and subscription references derived from the eShop account ID and plan handle. Repeating enrollment for the same account and plan returns the existing subscription, even if its Maxio state has changed. A new in-memory run generates new account IDs for the seeded users. Use a persistent Identity database for stable account IDs across restarts.

Set `Maxio:BaseUrl` to use an explicit API base address. Outside development, supply Maxio settings through deployment configuration and configure a private `Authentication:JwtSigningKey` of at least 32 UTF-8 bytes. Use the same signing key in Web if it issues tokens for the API. Restrict seeded demo credentials to sandbox deployments.

