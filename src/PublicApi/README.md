# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify subscription billing in the Maxio sandbox

1. Load the sandbox environment values into the PublicApi user-secrets store. Run the commands from the repository root in PowerShell.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
   ```

   Optional `Maxio:BaseUrl` overrides the subdomain-derived HTTPS address and can include an API path prefix. Section settings take precedence over the three matching environment variables.

2. Check the local HTTPS certificate and start PublicApi using the profile in your assigned port block.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `/swagger` on the HTTPS address printed by PublicApi. Execute `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. Copy the returned token into Swagger's **Authorize** dialog as `Bearer <token>`.
4. Execute `GET /api/subscription-plans`. Check that `eshop-pro` and `basic-plan` list 29900 and 2900 cents in USD, each billed every month.
5. Execute `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect HTTP 201 and a subscription with its ID, plan, recurring price, state, and next billing date. Repeat the request and expect HTTP 200 with the same ID. Signup uses recurring invoice collection.
6. Execute `GET /api/my-subscriptions` and verify that the subscription appears once. You can repeat the flow with `basic-plan` to add a second subscription to the same account.

A repeated signup for the same account and plan returns the existing Maxio subscription, including after cancellation. Maxio owns the customer and subscription records. Use a durable Identity database to retain the shopper IDs that link to those records across restarts.

For a deployment, provision a private `Authentication:JwtSigningKey` of at least 32 bytes and share it between hosts that issue and validate the application's tokens. The local walkthrough uses the reference app's demo credentials and signing key.

