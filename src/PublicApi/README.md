# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify subscription billing

1. From the repository root, run this in PowerShell to load the sandbox settings into the PublicApi user-secrets store.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   `Maxio:BaseUrl` is optional and overrides the subdomain-derived address. On machines with a different plugin installation path, set `MaxioAdvancedBillingSdkProject` to the installed plugin SDK's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` path before building.

2. Check the HTTPS certificate with `dotnet dev-certs https --check --trust`. Launch the API with the in-memory database and the `PublicApi` launch profile.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In a second terminal, use the HTTPS URL printed by PublicApi. Authenticate, list the available plans, then enroll using an offered handle.

   ```powershell
   $base = 'https://localhost:19123'
   $login = Invoke-RestMethod "$base/api/authenticate" -Method Post -ContentType 'application/json' `
     -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $auth = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$base/api/subscription-plans" -Headers $auth
   $enrollment = @{ planHandle = 'eshop-pro' } | ConvertTo-Json
   Invoke-RestMethod "$base/api/subscriptions" -Method Post -Headers $auth -ContentType 'application/json' `
     -Body $enrollment
   Invoke-RestMethod "$base/api/my-subscriptions" -Headers $auth
   ```

4. Repeat the `POST` with the same plan handle. The response returns the existing subscription ID and the current price, state and next billing date. A new enrollment returns `201`, and a replay returns `200`. An enrollment awaiting Maxio confirmation returns `503` and can be checked by repeating the same `POST`.

Cardless enrollment uses Maxio invoice collection. Each shopper can enroll once per offered plan. The account endpoint reads subscriptions from Maxio, including provider-side updates. Existing JWTs issued before this change need to be refreshed through `/api/authenticate` to include the shopper ID.

With SQL Server, the catalog database migration adds `BillingWriteClaims` to enforce duplicate protection across PublicApi instances. In-memory claims last for the current run, and the two built-in development users keep stable references so their subscriptions can be found again after restart. If a write remains unresolved, inspect its reference in Maxio before releasing the local claim. Later requests recover any subscription found at that reference.

Outside Development, configure `Authentication:JwtSigningKey` through deployment secrets. Configure the same signing key for any Web host that issues PublicApi tokens. The sample accounts can access their billing records in Development.

