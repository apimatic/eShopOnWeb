# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses the Maxio Advanced Billing plugin's bundled SDK. Building it requires the .NET 10 SDK. PublicApi targets .NET 8. The project reference defaults to the plugin installation in this workspace. For another installation, set the `MaxioSdkProject` environment variable to the absolute path of `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` in that installation before building.

### Verify against the sandbox

1. If your local user-secrets are empty, load them from the sandbox environment in PowerShell.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

2. Check the HTTPS certificate and run PublicApi using its assigned launch profile.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `/swagger` at the HTTPS address printed by PublicApi. Call `POST /api/authenticate` with the seeded demo login `demouser@microsoft.com` and password `Pass@word1`. In Swagger's **Authorize** dialog, enter `Bearer ` followed by the returned token.
4. Run `GET /api/subscription-plans`. Check the returned handles, prices in cents, and billing intervals. Run `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. A new enrollment returns HTTP 201 with the Maxio subscription ID, plan, price, currency, state, and next billing date.
5. Repeat the same POST. It returns HTTP 200 with the same subscription ID. A request made while enrollment is still being confirmed can return HTTP 202 with `Retry-After`. Repeat that request after the indicated delay. Run `GET /api/my-subscriptions` to see the current Maxio record. Repeat with `basic-plan` to check the separate enrollment.

### Runtime configuration

Set `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` through your configuration provider. Use `Maxio:BaseUrl` to supply an exact API base address when needed. Billing uses the configured site's product family and creates remittance subscriptions so Maxio can invoice without a card. Each shopper can enroll once per plan handle. Restart PublicApi after changing the Maxio configuration.

Outside Development, a billing-enabled PublicApi requires a private `Jwt:SigningKey` of at least 32 bytes. Use the same setting for the Web host if it issues JWTs for PublicApi callers.

Use the existing SQL Server catalog and identity databases for durable operation. The catalog migration adds the write claims table. An unresolved claim keeps its Maxio reference and creation time so an operator can investigate it in Maxio. PublicApi checks the reference on repeat requests and records the resulting provider ID when available. The in-memory demo recreates the local users and claims on restart. Maxio retains the sandbox records from the earlier run.

