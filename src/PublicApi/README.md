# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscriptions in the sandbox

1. From the repository root, load the sandbox environment variables into the PublicApi user-secrets store and start the API in Development. Use the HTTPS address printed by the launch profile, which is `https://localhost:18243` in this checkout.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another PowerShell window, sign in as the demo shopper to get a JWT and list eligible plans.

   ```powershell
   $api = 'https://localhost:18243/api'
   $login = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
   $session = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' -Body $login
   $headers = @{ Authorization = "Bearer $($session.token)" }
   Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   ```

3. Subscribe, repeat the same request, and check your account. The sandbox Pro plan should show `29900` cents in `USD`, state `active`, and a `nextBillingAt` timestamp. The first successful request returns `201`, and a repeat returns `200` with the same subscription ID. An overlapping request can return `409` while Maxio is confirming signup. Retry the same request to retrieve the result.

   ```powershell
   $request = @{ planHandle = 'eshop-pro' } | ConvertTo-Json
   Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' -Body $request
   Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' -Body $request
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
   ```

PublicApi derives the API address from `Maxio:Subdomain`. Set `Maxio:BaseUrl` to override it, including any path prefix. PublicApi lists current products in the configured family that support signup without a payment profile or shipping address. Maxio handles invoicing and supplies all subscription details returned by the API.

Each Identity user can enroll once per plan handle. The catalog database reserves signups to prevent duplicate billing across API instances. If a provider request times out after submission, subsequent requests look up the same reference in Maxio. A persistent `409` requires reconciling the saved reference in `MaxioSignups` with Maxio before releasing the reservation. In-memory development data, including demo user IDs and signup reservations, resets when the API restarts. Maxio retains sandbox subscriptions after that restart.

For deployment, configure the same private `Jwt:SigningKey` in PublicApi and Web when both hosts issue API tokens. Replace the reference app's seeded demo credentials before using a live billing site.
