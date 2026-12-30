# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Recurring subscriptions

PublicApi uses Maxio Advanced Billing independently of the basket and checkout. Use a sandbox site for development. The client follows [the local OpenAPI contract](../../maxio-spec/maxio/openapi.yaml).

### Configuration

PublicApi reads the `Maxio` section. For a new development machine, run this once from the repository root in PowerShell with the sandbox environment variables supplied.

```powershell
@{
    "Maxio:ApiKey" = $env:MAXIO_API_KEY
    "Maxio:Subdomain" = $env:MAXIO_SITE_SUBDOMAIN
    "Maxio:ProductFamilyHandle" = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

The three environment variables also act as fallbacks for missing section values. The default server is `https://{site}.chargify.com`. Optional `Maxio:BaseUrl` replaces it, including any base path. Use only a trusted HTTPS address for real credentials. No server or authorization data is supplied by the shopper.

### Verify in PowerShell

1. Start PublicApi from the repository root. Keep this instance running for all requests.

   ```powershell
   $env:UseOnlyInMemoryDatabase = "true"
   $env:DOTNET_ROLL_FORWARD = "Major"
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another shell, sign in and browse the available plans. Use the HTTPS address printed by PublicApi if your port assignment differs.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

3. Choose a listed product handle. The following creates a real sandbox subscription. Running the POST twice should give HTTP 201 then 200 with the same subscription ID. The account view should contain one matching entry.

   ```powershell
   $handle = Read-Host "Product handle"
   $body = @{ productHandle = $handle } | ConvertTo-Json
   1..2 | ForEach-Object {
       $result = Invoke-WebRequest "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body
       $result.StatusCode
       $result.Content
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

### Billing behavior

- Sign in again for a fresh JWT containing the Identity user ID. The customer reference is `eshop-{userId}`. In-memory Identity creates new user IDs on restart. Persistent Identity preserves the link across restarts. Maxio retains sandbox records independently.
- The catalog includes unarchived, card-optional products with handles in the configured family. Each plan has a recurring price in cents, currency, interval and interval unit. The only POST field is `productHandle`.
- The account email comes from Identity. Since the user model has no name fields, Maxio receives “eShop Shopper” for the required first and last names. Billing uses remittance on Relationship Invoicing sites and invoice collection on legacy sites. This creates recurring invoices without collecting a card.
- Each user can enroll once per product handle. Repeating the request returns the existing state, including canceled or expired enrollments. Reactivation is outside these routes. A per-user lock serializes signup in memory or across instances sharing the SQL Server Identity database. Failed writes are reconciled against Maxio before returning an error.
- The account view reads Maxio on every call. It shows the subscribed price and uses `next_assessment_at` for `nextBillingAt`, falling back to `current_period_ends_at`. The date can be null. Only subscriptions from the configured product family appear.
- Unknown plans and malformed input return 400. Missing bearer authentication returns 401. A rejected enrollment returns 422. Billing failures return 502, 503 or 504 without exposing upstream payloads.

Run `dotnet test tests/PublicApiIntegrationTests` to exercise the HTTP flow against an in-process Maxio test double without making sandbox writes.

