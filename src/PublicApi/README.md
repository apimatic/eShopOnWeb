# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify subscription billing

1. From the repository root, load the sandbox configuration into PublicApi user-secrets and start the API on its assigned HTTPS port. Run `dotnet dev-certs https --trust` if your development certificate is untrusted.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

   $env:ASPNETCORE_ENVIRONMENT = 'Development'
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $api = 'https://localhost:' + ([int]$env:APP_PORT_BLOCK_BASE + 3)
   dotnet run --project src/PublicApi --no-launch-profile --urls $api
   ```

2. In a second PowerShell session, sign in and browse plans.

   ```powershell
   $api = 'https://localhost:' + ([int]$env:APP_PORT_BLOCK_BASE + 3)
   $login = Invoke-RestMethod "$api/api/authenticate" -Method Post -ContentType 'application/json' -Body (
     @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json)
   $headers = @{ Authorization = "Bearer $($login.token)" }
   (Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers).plans
   ```

3. Subscribe with a handle from the returned plans and repeat the same request. A new enrollment returns `201`. A repeated enrollment returns `200` with the same subscription ID.

   ```powershell
   $body = @{ planHandle = 'eshop-pro' } | ConvertTo-Json
   Invoke-RestMethod "$api/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$api/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
   ```

4. Read the account's subscriptions and check the plan, price in cents, currency, state, and next billing date.

   ```powershell
   (Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers).subscriptions
   ```

### Configuration and behavior

- Set `Maxio:BaseUrl` or `Maxio__BaseUrl` to override the derived Maxio API address. An override can include an API path prefix.
- Plan browse includes current products in the configured family that support signup without a card or shipping address. Maxio handles recurring collection by invoice. eShopOnWeb Identity has email but no name fields, so new Maxio customers use the account email and the display name eShop Shopper. [Maxio signup documentation](https://ahshaikh.mintlify.app/core-concepts/subscription-signup)
- Each Identity user ID maps to a unique Maxio customer reference. Signup uses a subscription reference for each user, family, and plan, plus Maxio's duplicate prevention token. Repeating signup for a plan returns the existing subscription and its current state, including after a cancellation. In-memory runs recreate the seed users with new IDs on restart, so each run has fresh billing identities. [Maxio duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention)
- Set `Authentication__JwtSigningKey` to a privately generated value of at least 32 bytes for deployments. Configure the same value on PublicApi and Web when both hosts issue tokens for the API.
