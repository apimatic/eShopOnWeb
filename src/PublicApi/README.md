# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify subscriptions in the Maxio sandbox

1. Use the .NET 10 SDK and ASP.NET Core 8 runtime. The build references the SDK bundled with the installed Maxio Advanced Billing plugin. If your plugin lives outside the default Codex plugin cache, set the `MaxioSdkProject` environment variable to the full path to `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` in that plugin.
2. Set `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` in PublicApi user-secrets. They are already set in this workspace for the sandbox. To load those values when setting up another clone, run the following from the repository root.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   Set `Maxio:BaseUrl` when you want to supply the full API base URL. PublicApi uses it as supplied, including any path prefix.

3. Check the certificate and start PublicApi on the ports in its launch profile. On this machine the Swagger UI is at [https://localhost:18363/swagger](https://localhost:18363/swagger).

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

4. In Swagger, call `POST /api/authenticate` as `demouser@microsoft.com` with the seeded demo password. Click **Authorize** and enter `Bearer <token>`. [Demo password in AuthorizationConstants.cs](../ApplicationCore/Constants/AuthorizationConstants.cs)
5. Call `GET /api/subscription-plans`. In the seeded sandbox, Pro is USD 299/month and Basic is USD 29/month. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}` or choose another listed handle. The response gives the subscription ID, plan, recurring price in cents, currency, state, and next billing date.
6. Repeat the signup and check that the subscription ID stays the same. A new enrollment returns `201`, a confirmed replay returns `200`, and a signup awaiting confirmation returns `409`. Call `GET /api/my-subscriptions` to see the current record from Maxio.

The signup uses Maxio remittance collection for cardless invoice billing. Each shopper can enroll once per plan through this endpoint. If Maxio's response is lost, PublicApi looks up the write by reference. An unresolved lookup keeps its database claim and later requests check Maxio again. Confirm the outcome in Maxio before manually clearing an unresolved claim.

For SQL-backed production billing, set `Authorization__JwtSigningKey` to a secret containing at least 32 random bytes encoded as base64. Give both hosts the same key when Web issues tokens for PublicApi. The Identity database migration adds the write claims table.

