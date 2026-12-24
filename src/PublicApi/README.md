# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Subscriptions are separate from the basket and order flow. The HTTP contract for the hand-written Maxio adapter is `maxio-spec/maxio/openapi.yaml` and its referenced schemas. Use a sandbox with remittance billing enabled: enrollment invoices the customer without taking a card. An active subscription does not imply the invoice was paid.

### Local verification (PowerShell, repository root)

1. On a new machine, import the provisioned sandbox variables into PublicApi user-secrets. `MAXIO_ENVIRONMENT` identifies the environment, not an API hostname. The optional `Maxio:BaseUrl` replaces the entire site root (including any path prefix); use a trusted HTTPS address because it receives the API key. No override is needed for Maxio.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
   ```

2. Start the API using the assigned launch profile:

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In another PowerShell terminal, authenticate and list the active, card-free plans. Use the HTTPS address printed at startup if not using the assigned port block.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

4. Choose a returned handle. This creates a real sandbox subscription. Repeat the POST to see the same ID (`201` for creation, `200` for a replay), then check the account. Prices are integer cents. `nextBillingDate` uses the next assessment, falling back to the period end.

   ```powershell
   $handle = Read-Host 'Product handle'
   $body = @{ productHandle = $handle } | ConvertTo-Json
   1..2 | ForEach-Object {
     Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

Maxio is read on every account request. The customer reference is derived from the immutable Identity user ID, never the submitted email. Enrollments are serialized per customer; the same plan can be purchased again after cancellation, expiration or failed creation. A different plan is a separate subscription, not an upgrade. SQL Server hosts coordinate through a transaction-owned application lock on the shared Identity database. In-memory runs have process-local locks and generate new seeded user IDs on restart; **sandbox records persist** even though the local identities do not. Obtain a fresh token after restarting.

`dotnet test tests/PublicApiIntegrationTests` exercises the routes against an isolated HTTP handler, without Maxio credentials or external writes. For production use persistent Identity, replace the reference app's demo JWT signing key and seeded credentials, and supply the `Maxio` section through secure configuration.

