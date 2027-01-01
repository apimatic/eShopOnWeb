# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify subscription billing in the Maxio sandbox

1. From the repository root, copy the sandbox settings into PublicApi user-secrets.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

2. Check the development certificate and start PublicApi in memory. Use the PublicApi launch profile when its ports are within your assigned block. If the ASP.NET Core 8 runtime is unavailable and a later runtime is installed, set `DOTNET_ROLL_FORWARD=Major` before starting.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `/swagger` on the PublicApi HTTPS address. Call `POST /api/authenticate` with `demouser@microsoft.com` and `Pass@word1`. In Swagger's **Authorize** dialog, enter `Bearer ` followed by the returned token.
4. Call `GET /api/subscription-plans`. The sandbox includes `eshop-pro` at USD 299.00 per month and `basic-plan` at USD 29.00 per month.
5. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. A confirmed signup returns `201` with the plan, price in cents, currency, billing interval, state and next billing date. Repeating the call returns `200` with the same subscription ID. If Maxio is still processing, the API returns `202` and a `Retry-After` header. Call `GET /api/my-subscriptions` to see the current state and billing date in the shopper's account.

Maxio owns the customer and subscription records. The customer's reference is tied to the shopper's ASP.NET Identity user ID. Keep the same PublicApi process running during an in-memory demo because restarting recreates the demo users with new IDs. Each account can enroll once per plan through this endpoint, and repeat requests return the existing subscription and its current state. Signups use invoiced collection in Maxio.

`Maxio:BaseUrl` can override the API address derived from `Maxio:Subdomain`. For a deployment with multiple instances or stable tokens across restarts, set `Authentication:JwtSigningKey` to the same base64-encoded random key of at least 32 bytes on each PublicApi instance, and use a persistent Identity database.

