# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing for product prices, enrollment and current account state.
All three routes require a bearer token from `POST /api/authenticate`. Sign in again if
your token predates the addition of the Identity user ID claim.

| Route | Behavior |
| --- | --- |
| `GET /api/subscription-plans` | Returns `plans` with product handles, names, prices in cents, currency and billing intervals. Excludes archived products, products without a handle and those requiring a card or shipping address. |
| `POST /api/subscriptions` | Accepts a JSON `productHandle` from the list. Returns `201` for a new subscription or `200` for an existing one. |
| `GET /api/my-subscriptions` | Returns `subscriptions` in the configured family, including historical states. Returns an empty list before enrollment. |

The POST and account responses use the subscription's recurring price and Maxio's
`next_assessment_at` for `nextBillingDate`. The date can be null or reflect a payment
retry. Card-free signup uses remittance, so Maxio invoices the customer without
automatically charging a card. The account supplies the email. Because Identity has no
first and last name fields, new billing customers use the display name “eShop Shopper”.

### Verify in PowerShell

1. From the repository root, with the sandbox variables set, initialize the PublicApi
   user-secrets store once. This keeps the values outside the checkout.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   The section takes precedence over the three environment variable fallbacks.
   Optional `Maxio:BaseUrl` replaces subdomain derivation and preserves path prefixes.
   Use HTTPS except for loopback tests. Only point this override at a trusted service
   since requests carry billing credentials.

2. Start PublicApi on the assigned HTTPS port.

   ```powershell
   $env:ASPNETCORE_ENVIRONMENT = 'Development'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:ASPNETCORE_URLS = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)"
   dotnet run --project src/PublicApi --no-launch-profile
   ```

3. In another PowerShell window, authenticate and choose a plan from the returned list.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body (
     @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json)
   $headers = @{ Authorization = "Bearer $($login.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

4. Enroll in the seeded Pro plan twice, then check the account. Both responses should
   show the same subscription ID with one matching entry in the account.

   ```powershell
   $body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
   1..2 | ForEach-Object {
     (Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body).subscription
   }
   (Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions
   ```

   Stop the host with Ctrl+C. In-memory Identity assigns new user IDs on restart.
   Use persistent Identity storage to keep the same link to Maxio across restarts.
   Before deployment, replace the sample JWT signing key and demo accounts.

### Duplicate prevention and failures

The unique customer reference is derived from the Identity user ID. Enrollment is
serialized per shopper within the process. Maxio also receives a deterministic
[uniqueness token](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention)
for each write. The service checks the customer's subscriptions before enrollment
and reconciles conflicts and timeouts against Maxio. A canceled, expired or failed
signup allows a new enrollment. Different handles can be subscribed independently.

Invalid input returns `400`, an unavailable plan returns `404` and rejected enrollment
returns `422`. On `409` or a billing service error (`502`, `503`, `504`), check the
account before retrying. Back off on `503`, which includes rate limiting.
Run `dotnet test tests/PublicApiIntegrationTests` for isolated tests with a simulated
billing service. No Maxio credentials are required for these tests.

