# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi offers recurring plans from the configured Maxio product family. Signups use invoice billing so shoppers can enroll without submitting a payment method. The account endpoint reads current subscription details from Maxio.

### Run against the sandbox

1. Use the .NET 10 SDK and ASP.NET Core 8 runtime. The build references the SDK bundled with the Maxio Advanced Billing plugin. If your plugin is installed elsewhere, set the `MaxioAdvancedBillingSdkRoot` environment variable to its `sdk/dotnet` directory before building.
2. From the repository root, import the sandbox values into PublicApi user-secrets.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

3. Start PublicApi with the HTTPS endpoint in the assigned port block. This session's `PublicApi` profile uses port 18843.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

4. In another PowerShell window, sign in, browse the available plans, and enroll in Pro.

   ```powershell
   $base = 'https://localhost:18843'
   $login = Invoke-RestMethod "$base/api/authenticate" -Method Post `
       -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }

   (Invoke-RestMethod "$base/api/subscription-plans" -Headers $headers).plans
   $body = '{"planHandle":"eshop-pro"}'
   $signup = Invoke-RestMethod "$base/api/subscriptions" -Method Post `
       -Headers $headers -ContentType 'application/json' -Body $body
   $signup
   ```

5. Repeat the signup call with the same handle. The first response is HTTP 201 and a repeat is HTTP 200 with the same subscription ID. Confirm the plan, price in cents, state, and next billing date in your account. Use `basic-plan` to try the other seeded plan.

   ```powershell
   (Invoke-RestMethod "$base/api/my-subscriptions" -Headers $headers).subscriptions
   ```

### Deployment configuration

Use `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` from a configuration provider. `Maxio:BaseUrl` optionally supplies the exact API base URL. A deployment without a `Maxio` section can run the one-time commerce endpoints. Restart PublicApi after rotating the Maxio API key.

With billing configured outside Development, set `Authentication:JwtSigningKey` to a private secret of at least 32 bytes. Use the same value on Web and PublicApi if Web issues JWTs for PublicApi. Apply the identity database migration to make signup claims durable across hosts and restarts. The local in-memory settings create new demo identities and clear signup claims on restart. Existing sandbox subscriptions remain in Maxio.

Each account can enroll once per plan through this endpoint. If a write reached Maxio but its reply was lost, the API looks up the record by its reference before reporting the outcome. An unresolved claim stays in the identity database to prevent duplicate enrollment. Use the claim key in the warning log to investigate the outcome before clearing an unresolved claim.

