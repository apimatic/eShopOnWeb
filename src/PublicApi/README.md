# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscriptions

1. Use the .NET 10 SDK to build the plugin SDK and the app. PublicApi references the Maxio Advanced Billing plugin's generated SDK in place. If your plugin is installed elsewhere, set the `MaxioSdkProject` environment variable to the absolute path of the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`.
2. From the repo root, load the sandbox settings into PublicApi's development user-secrets. The optional `Maxio:BaseUrl` setting replaces the SDK's site URL template.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi | Out-Null
   ```

3. Start PublicApi on the project's assigned HTTPS port. Use the trusted ASP.NET Core dev certificate. The PublicApi launch profile selects Development and uses port 54963 in this workspace.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet dev-certs https --check --trust
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

4. In Swagger at `https://localhost:54963/swagger`, call `POST /api/authenticate` with the seeded `demouser@microsoft.com` account and the repo's demo password `Pass@word1`. Select **Authorize** and enter `Bearer ` followed by the returned token.
5. Call `GET /api/subscription-plans`. For the seeded catalog, Basic is USD 29/month and Pro is USD 299/month. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. A new subscription returns HTTP 201 with its Maxio ID, plan, price in cents, currency, state, and next billing date.
6. Call `GET /api/my-subscriptions` and confirm the same ID appears. Submit the same handle again and confirm HTTP 200 with the same ID. A simultaneous submit may return HTTP 409 with `Retry-After` while the first request is in progress.

The flow offers card-free plans and uses Maxio remittance collection so invoices remain payable separately. Maxio supplies current subscription details. The Identity database stores write claims for each shopper and plan. The in-memory profile resets shoppers and claims on restart. Use the existing SQL Server Identity configuration and the included migration for durable claims.

The PublicApi process can generate its own JWT signing key when billing is enabled. Set the same private `Jwt:SigningKey` on Web and PublicApi when Web issues tokens for that API, or on all PublicApi replicas when tokens need to survive restarts or work across replicas.

