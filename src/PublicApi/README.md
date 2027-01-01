# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing for recurring subscriptions. The three endpoints require a bearer token from `POST /api/authenticate`. Sign in again if your token predates the Identity user ID claim.

| Method and route | Behavior |
| --- | --- |
| `GET /api/subscription-plans` | Returns `plans` with each product's handle, name, recurring price in cents and billing interval. Only available products with handles in the configured family that allow card-free enrollment are offered. |
| `POST /api/subscriptions` | Accepts `{"productHandle":"<selected handle>"}`. Returns `201` for a new subscription or `200` for an existing enrollment in the same plan. A different handle enrolls the shopper separately. |
| `GET /api/my-subscriptions` | Reads the shopper's subscriptions in this family from Maxio, including historical records. Returns an empty list before enrollment. |

Subscriptions use remittance billing on a site with Relationship Invoicing. Maxio issues invoices. This API does not collect payment details or charge a card. The response includes the plan at the subscribed price, currency, state and `nextBillingAt` with its time zone offset when available. Prices describe the recurring product charge, excluding any invoice adjustments.

The customer reference uses the Identity user ID. The email comes from the account. Identity has no name fields, so the required first and last names default to “eShop Shopper”. The API checks existing enrollments and uses Maxio uniqueness tokens for concurrent or repeated writes. After a timeout or conflict, check `GET /api/my-subscriptions` before resubmitting. The API never automatically retries a write.

## Verify with PowerShell

1. From the repository root, load the supplied sandbox environment variables into PublicApi's development user-secrets if they aren't already configured.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   The three environment variables also serve as fallbacks. An optional `Maxio:BaseUrl` overrides subdomain routing and preserves the supplied path prefix. Use HTTPS for Maxio. Local test doubles can use loopback HTTP.

2. Start PublicApi in the assigned port block. Keep this process running for the entire check. Restarting the in-memory database generates new Identity IDs for the demo accounts, while Maxio retains the original customers and subscriptions.

   ```powershell
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In a second PowerShell window, authenticate and inspect the plans.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
   $auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $login
   $headers = @{ Authorization = "Bearer $($auth.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

4. Select a handle from the list. The following sends two real sandbox requests. Expect the same subscription ID twice and one corresponding entry on the account.

   ```powershell
   $body = @{ productHandle = Read-Host 'Plan handle' } | ConvertTo-Json
   1..2 | ForEach-Object {
       Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body |
           ConvertTo-Json -Depth 5
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

Run `dotnet test tests/PublicApiIntegrationTests` for automated checks using an in-process billing substitute.

