# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses the signed-in Identity user ID as the basis for a unique Maxio customer reference. It reads billing data from Maxio on each account request. Existing basket and order endpoints are independent.

### Configure a sandbox

Use the PublicApi user-secrets store in Development. Run this from the repository root only when setting up a new machine or changing sandbox credentials.

```powershell
@{ Maxio = @{
    ApiKey = $env:MAXIO_API_KEY
    Subdomain = $env:MAXIO_SITE_SUBDOMAIN
    ProductFamilyHandle = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

The optional `Maxio:BaseUrl` overrides the derived HTTPS site URL, including any path prefix. Use only a trusted destination because it receives the API key. HTTP is allowed for loopback tests. For deployed hosts use a secret provider for the same configuration keys.

### Verify in PowerShell

1. Start PublicApi in Development from the repository root.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another terminal, sign in and browse eligible plans. Use the HTTPS port printed by PublicApi if the launch profile differs.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

3. Choose a listed plan. This example creates a real sandbox enrollment for the plan named Pro Plan. Adjust the name for a different catalog.

   ```powershell
   $plan = $plans | Where-Object name -eq 'Pro Plan' | Select-Object -First 1
   $body = @{ productHandle = $plan.productHandle } | ConvertTo-Json
   1..2 | ForEach-Object {
       $result = Invoke-WebRequest "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body
       $result.StatusCode
       $result.Content
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

4. A fresh account gets `201` then `200` with the same subscription ID. Check the plan, recurring price in cents, currency, state and `nextBillingAt` in the account response. Omit the bearer header to verify `401`. Stop the host with Ctrl+C.

### Behavior

- Only unarchived products with handles in the configured family that do not require a card are offered. Signup requests invoice collection. An active subscription does not indicate that an invoice was paid.
- The account email comes from Identity. Its user model has no personal name fields, so the two required customer name fields use “eShop Shopper”.
- A shopper can enroll in distinct plans. Repeating the same handle returns the existing subscription in its current state, including a canceled subscription. This endpoint does not reactivate it.
- Writes use [Maxio duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) and reconcile ambiguous results by reading Maxio. If the API cannot confirm an enrollment, check the account before retrying. The next billing timestamp uses Maxio's next assessment, which can be a retry or null.
- In-memory Identity creates new user IDs on restart. Sandbox billing records remain in Maxio. A persistent Identity database preserves the association.
- Run `dotnet test tests/PublicApiIntegrationTests` for the offline HTTP tests. They use a simulated billing service.

