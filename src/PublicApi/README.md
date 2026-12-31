# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscriptions

1. With the sandbox environment variables set, load the development user-secrets from the repository root and start PublicApi. The `PublicApi` launch profile supplies the HTTPS port. The Web storefront is not needed.

   ```powershell
   @{
     Maxio = @{
       ApiKey = $env:MAXIO_API_KEY
       Subdomain = $env:MAXIO_SITE_SUBDOMAIN
       ProductFamilyHandle = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
     }
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In a second PowerShell terminal, sign in and list the plans. Use the HTTPS address in the PublicApi startup log if it differs from this example.

   ```powershell
   $api = 'https://localhost:18963/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' `
     -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   ```

3. Subscribe using a handle from the list, then read the account’s subscriptions. Expect `201 Created` for the first request and `200 OK` with the same subscription ID on replay. A concurrent request can return `503` while Maxio confirms the signup. Retry the same body to retrieve the result.

   ```powershell
   $body = '{"planHandle":"eshop-pro"}'
   Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers `
     -ContentType 'application/json' -Body $body
   (Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions
   ```

The seeded Pro and Basic plans return 29,900 and 2,900 USD cents per month, respectively. Both use invoice collection and return the Maxio state and next scheduled billing date. The API identifies the shopper by the Identity user ID in the JWT, so sign in again if you previously obtained a token without that claim. In-memory mode recreates the demo identity and local enrollment reservations on restart.

### Configuration and recovery

Set `Maxio:BaseUrl` only when you need to override the default `https://{subdomain}.chargify.com` address. Each plan list uses the configured Maxio family, and each account read comes from Maxio. Maxio requires customer name fields, so the integration sends the generic name “eShop Shopper” with the account email when it creates the customer.

The SQL Server migration adds the enrollment reservation used to prevent duplicates across PublicApi instances. The same shopper and plan handle resolve to the same subscription, including after a cancellation in Maxio. When a signup response is uncertain, the API keeps the reservation and reconciles through Maxio’s subscription reference lookup. If it remains pending, check the reservation reference and provider activity before clearing a reservation for a write confirmed to have failed.

