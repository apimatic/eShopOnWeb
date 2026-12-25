# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

The Public API uses Maxio Advanced Billing as the source of subscription and price data. It lists non-archived products in the configured product family, and supports enrollment in products that do not require a payment profile. Enrollment uses invoice collection (`remittance` on Relationship Invoicing sites, `invoice` on legacy sites); it does not collect a card or payment. The collection method is included in the plan and subscription responses. Confirm that this collection method and the displayed price are appropriate before subscribing.

Configure the following in the `Maxio` section using a secret store or environment variables (`Maxio__...`): `ApiKey`, `Subdomain`, `ProductFamilyHandle`, and optionally `BaseUrl`. Without the override the US endpoint is `https://{Subdomain}.chargify.com/`; for EU hosting set `BaseUrl` to the site's `https://{site}.ebilling.maxio.com/` URL. The override replaces the derived base address. An API key is sent using HTTP Basic authentication. HTTPS is required except for a loopback test server.

The API also requires a random, private `Authentication:JwtKey` of at least 32 UTF-8 bytes. The Web host needs the same value if it issues tokens for the API. Existing tokens signed with the sample's old public key will no longer work. Replace the sample seeded credentials and secure authentication before production deployment.

### Local sandbox verification (PowerShell)

1. Set the supplied `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_DEFAULT_PRODUCT_FAMILY` environment variables. Store them outside the repository, together with a new JWT signing key:

   ```powershell
   dotnet user-secrets set --project src/PublicApi Maxio:ApiKey $env:MAXIO_API_KEY
   dotnet user-secrets set --project src/PublicApi Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN
   dotnet user-secrets set --project src/PublicApi Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   $jwtKey = [Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(48))
   dotnet user-secrets set --project src/PublicApi Authentication:JwtKey $jwtKey
   dotnet user-secrets set --project src/Web Authentication:JwtKey $jwtKey
   ```

2. In a terminal, start the API on an assigned port. The in-memory database is for local testing only. If the .NET 8 runtime is missing, also set `$env:DOTNET_ROLL_FORWARD='Major'`.

   ```powershell
   $env:ASPNETCORE_ENVIRONMENT='Development'
   $env:UseOnlyInMemoryDatabase='true'
   $env:ASPNETCORE_URLS="https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)"
   dotnet run --no-launch-profile --project src/PublicApi
   ```

3. In another terminal authenticate, inspect plans, subscribe, and read the account. The sample credentials below are for the locally seeded user. Select a handle returned by the plans endpoint; the example uses the sandbox Pro plan. Repeating the POST returns the same enrollment, or 202 while reconciliation is pending.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
   ```

JWT authentication is required for all three endpoints. `nextBillingDate` is Maxio's current-period end, while `nextAssessmentAt` can differ after a failed payment. Maxio is queried on every account read. The subscription's own price, currency and state are shown, rather than replacing them with today's catalog price.

### Enrollment safety and operations

A customer uses the immutable Identity user ID as its Maxio reference; Maxio enforces its uniqueness. Before issuing a subscription creation request the API commits a uniquely keyed Identity database reservation for the site, family, user and product. Only the winner sends the request. Retries look up its generated Maxio subscription reference and never blindly reissue a creation request, even after a timeout, a 422, or a process crash. A 202 means the reservation exists but Maxio has not returned a matching subscription. A reservation is intentionally retained even if the outbound request may never have reached Maxio: an operator must investigate Maxio and the application logs before deciding whether to remove it. Do not delete unresolved reservations while a request may still complete. A reservation currently permits one enrollment per user and product, including after cancellation; re-enrollment requires a reviewed operational process.

Use a persistent shared SQL Identity database and apply the Identity migrations on every deployment. All API instances for a site must share that database. Changing the site or family configuration changes the reservation namespace; preserve configuration for existing enrollments. The sample in-memory database loses users and reservations on restart and cannot guarantee duplicate prevention across restarts or instances. The sandbox may retain records created during testing.

