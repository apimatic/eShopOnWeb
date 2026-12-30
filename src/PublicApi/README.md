# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi reads the Maxio Advanced Billing catalog and subscriptions directly. No local billing tables or migrations are needed. Basket and checkout are independent.

### Configuration

For development, use a Maxio sandbox with Relationship Invoicing enabled. With the sandbox environment variables available, run this from the repository root in PowerShell to populate the PublicApi user-secrets store.

```powershell
@{ Maxio = @{
    ApiKey = $env:MAXIO_API_KEY
    Subdomain = $env:MAXIO_SITE_SUBDOMAIN
    ProductFamilyHandle = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} } | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

The `Maxio:ApiKey`, `Maxio:Subdomain` and `Maxio:ProductFamilyHandle` settings take precedence over the corresponding environment variables above. Optional `Maxio:BaseUrl` replaces the default `https://{site}.chargify.com` base, including any path prefix. Use only a trusted billing server because the client sends the API key to this address.

### Verify a subscription

1. Start PublicApi from the repository root. Keep this instance running throughout the check. With in-memory Identity, restarting generates new user IDs, so the new accounts won't see the previous accounts' sandbox subscriptions.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In a second PowerShell terminal, authenticate the seeded shopper and browse the plans. Use the HTTPS port from the PublicApi launch profile.

   ```powershell
   $api = 'https://localhost:18203/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body (
       @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json)
   $headers = @{ Authorization = "Bearer $($login.token)" }
   (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans | Format-Table
   ```

3. Choose a handle from the list. This creates a real sandbox subscription with invoice collection (`remittance`). The request accepts optional `firstName` and `lastName` for new billing customers. They default to “eShop” and “Shopper” because the Identity profile has no name fields. Email and identity come from the authenticated account.

   ```powershell
   $handle = Read-Host 'Plan handle'
   $body = @{ planHandle = $handle } | ConvertTo-Json
   1..2 | ForEach-Object {
       $result = Invoke-WebRequest "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body
       $result.StatusCode
       ($result.Content | ConvertFrom-Json).subscription | ConvertTo-Json -Depth 4
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

4. Expect HTTP 201 for a new subscription and 200 for the repeat with the same ID. Check the account for one matching subscription. The plan price is in cents per interval. The account uses the subscribed price and Maxio's `next_assessment_at`, which may be null. The returned state is Maxio's current state. Repeat requests never reactivate canceled subscriptions.

The integration uses the [bundled OpenAPI contract](../../maxio-spec/maxio/openapi.yaml). It lists cardless, unarchived products by family handle. It looks up the customer by an Identity ID reference and reads subscriptions for that customer only. A per-process lock serializes signups for the shopper. Stable references and a fresh Maxio read reconcile retries and concurrent creation rejections. After a timeout, check the account and retry the same handle.

Run `dotnet test tests/PublicApiIntegrationTests` for the automated checks. The subscription tests replace the Maxio HTTP transport and require no sandbox credentials.

