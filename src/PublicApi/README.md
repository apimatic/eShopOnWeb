# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Use a Maxio Advanced Billing **test site**. A successful signup creates a recurring subscription and an invoice. It does not collect a card payment. The API uses `remittance` for Relationship Invoicing and `invoice` for legacy Statements. Basket and order checkout are independent.

### Verify from PowerShell

1. From the repository root, load the sandbox environment into the PublicApi development secret store once per site. Skip this step if already configured.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   The same environment variables are fallbacks for missing section values. The default server follows the US template in [Maxio's OpenAPI spec](../../maxio-spec/maxio/openapi.yaml). Set the optional `Maxio:BaseUrl` (or `Maxio__BaseUrl`) to override the server, including any path prefix. Use HTTPS for credentials. HTTP is supported for loopback test servers.

2. Start PublicApi with the assigned development profile.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In another PowerShell window, sign in with the seeded demo password from [AuthorizationConstants.DEFAULT_PASSWORD](../ApplicationCore/Constants/AuthorizationConstants.cs). Use the HTTPS port printed by PublicApi if the port block variable is unavailable.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = @{ username = 'demouser@microsoft.com'; password = (Read-Host 'Demo password' -MaskInput) }
   $auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body ($login | ConvertTo-Json)
   $headers = @{ Authorization = "Bearer $($auth.token)" }
   (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans | Format-Table
   ```

4. Choose a handle from the list. Check the recurring amount in cents, currency and interval before subscribing.

   ```powershell
   $body = @{ productHandle = (Read-Host 'Plan handle') } | ConvertTo-Json
   $request = @{ Uri = "$api/subscriptions"; Method = 'Post'; Headers = $headers; ContentType = 'application/json'; Body = $body }
   Invoke-RestMethod @request -StatusCodeVariable status | ConvertTo-Json -Depth 5
   $status
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

   A new enrollment returns **201**. Repeat the POST for **200** and the same subscription ID. A different handle creates a separate subscription. The account response reads current data from Maxio, including the subscribed price and state. `nextBillingDate` uses the next assessment, falling back to the period end, and may be null. All three endpoints require a bearer token.

### Operational notes

- Only non-archived products with handles in the configured family that allow cardless signup are offered. Unknown handles return 404. Invalid input returns 400. Provider validation failures return 422. Dependency failures return 502, 503 or 504 without exposing provider response bodies.
- The customer reference uses the Identity user ID. Identity holds no personal name fields, so new Maxio customers use the account email and the display name “eShop Shopper”. The two seeded in-memory accounts retain stable IDs across restarts. Other in-memory accounts are ephemeral.
- Enrollment is serialized per shopper using an in-process lock for the demo and a SQL Server application lock on the existing Identity database for shared deployments. A retry reuses a matching subscription unless it was canceled, expired or failed to create. An uncertain write is reconciled by reference. The API never automatically resends the POST.
- Before any live deployment, replace the reference app's sample JWT signing key and demo credentials, use persistent Identity storage, and review invoice collection and email settings.
- Run `dotnet test tests/PublicApiIntegrationTests` to exercise the endpoints against an in-process HTTP double without contacting Maxio.

