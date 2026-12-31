# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscriptions

1. Build with the .NET 10 SDK and the SDK project bundled with the Maxio Advanced Billing plugin. The project reference defaults to the plugin location in this workspace. On another machine, set the `MaxioSdkProject` environment variable or MSBuild property to the full path of the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`.
2. If you need to initialize user-secrets in a fresh environment, run this from the repository root with the sandbox variables loaded.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi/PublicApi.csproj
   ```

3. Start PublicApi using its assigned launch profile. Open the Swagger URL shown by the app.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

4. Call `POST /api/authenticate` with the seeded shopper `demouser@microsoft.com` and the app's demo password `Pass@word1`. In Swagger's **Authorize** dialog, enter `Bearer <token>` from the response.
5. Call `GET /api/subscription-plans`. The sandbox family includes `eshop-pro` at 29900 cents monthly and `basic-plan` at 2900 cents monthly.
6. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. A new enrollment returns HTTP 201 with the plan, recurring price, currency, state, and next billing date. Once Maxio confirms enrollment, repeating the same request returns HTTP 200 with the same subscription ID. An in-progress or uncertain enrollment returns HTTP 409 with `Retry-After`. Repeating the request checks Maxio for confirmation.
7. Call `GET /api/my-subscriptions` to see the authenticated shopper's provider records. To verify recovery after a local restart, sign in again and repeat this call.

The catalog uses the configured product family and each plan's default price in the site's currency. The cardless enrollment flow uses Maxio's remittance collection method, so the configured site must support relationship invoicing. An optional `Maxio:BaseUrl` replaces the subdomain-derived address. Use the existing SQL Server catalog database and its migrations for durable write claims outside the in-memory demo. Configured billing outside Development also requires a private `Authentication:SigningKey` of at least 32 bytes, shared by PublicApi replicas. Development generates a key at startup when the setting is absent.

