# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

PublicApi uses the [Advanced Billing OpenAPI contract](../../maxio-spec/maxio/openapi.yaml).
The plan list includes unarchived products with handles in the configured family that
allow signup without a card. Prices are integer cents in the indicated currency.
Enrollment uses invoice collection (`remittance` for Relationship Invoicing,
`invoice` for legacy Statements). An active subscription does not imply a paid invoice.

### Verify in the sandbox

1. From the repository root, configure PublicApi user-secrets if setting up a new machine.
   Use credentials for a Maxio test site. The site's subdomain selects the server.
   Only set `Maxio:BaseUrl` to override the full API base address, including any path prefix.
   Use HTTPS for remote servers. Outside Development, supply the same `Maxio` section
   through the deployment secret store.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

2. Start the API in PowerShell. Keep it running for the entire check.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In a second PowerShell window, use the HTTPS port printed by the API.
   The launch profile in this workspace uses the assigned port block's fourth port.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body (
     @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json)
   $headers = @{ Authorization = "Bearer $($login.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
   ```

4. Choose a returned handle. This example enrolls in Pro twice to check idempotency.
   Expect one `201` with `created: true` and one `200` with `created: false`, the same ID,
   and one matching account entry. Check the plan, price, currency, state and
   `nextBillingDate` (Maxio's nullable `next_assessment_at`).

   ```powershell
   $body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
   1..2 | ForEach-Object {
     $response = Invoke-WebRequest "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body
     $response.StatusCode
     $response.Content
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

The JWT identifies the Identity user. Maxio stores the shopper reference derived from
the immutable Identity ID. Identity supplies email but has no name fields, so new customers
use the display name **eShop Shopper**. Repeating a handle returns the existing subscription
in its current state, including a canceled one. A different handle starts a separate subscription.
After an uncertain response, check the account before retrying. PublicApi never automatically
replays a creation request.

The in-memory store generates new demo user IDs on restart. Existing sandbox subscriptions
remain in Maxio under the previous IDs. SQL Server deployments use the existing Identity
database to coordinate enrollment across instances and require no billing migrations.

Run `dotnet test tests/PublicApiIntegrationTests` for offline API checks with simulated Maxio responses.

