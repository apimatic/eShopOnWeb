# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Recurring subscriptions

PublicApi bills subscriptions through Maxio Advanced Billing separately from basket checkout.
The shopper chooses a product handle from the configured family. Each shopper can hold
one current subscription per handle. Enrollment uses invoice billing (`remittance`).
An active subscription confirms enrollment. Payment is collected separately.

### Local configuration

From the repo root, load the sandbox environment variables into PublicApi user-secrets
if they are not already set. The optional `Maxio:BaseUrl` overrides the derived site
address, including any path prefix. Use HTTPS except for a loopback test server.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

Start the API in PowerShell using the checked-in PublicApi launch profile.

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

### Verify in another PowerShell window

1. Authenticate the demo shopper and list the available plans.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
   $auth = Invoke-RestMethod "$api/authenticate" -Method Post -Body $login -ContentType 'application/json'
   $headers = @{ Authorization = "Bearer $($auth.token)" }
   (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   ```

2. Select a returned handle and post it twice. This creates a real sandbox subscription.
   The first request should return 201 and the second 200 with the same subscription ID.

   ```powershell
   $body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
   1..2 | ForEach-Object {
       $result = Invoke-WebRequest "$api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
       $result.StatusCode
       $result.Content
   }
   ```

3. Verify the ID, plan, recurring price in cents, currency, state and next billing date.
   The date is Maxio's next assessment time and can be null. A different shopper sees
   only their own subscriptions. Requests without the bearer token return 401.

   ```powershell
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

### Identity and retries

The API resolves the JWT user ID against Identity. The Maxio customer reference is
`eshop-{Identity user ID}`. Identity has no personal name fields, so the customer uses
the account email and the display name “eShop Shopper”. In-memory Identity creates new
user IDs on restart. Maxio retains previous subscriptions, so finish the check in one run.
Use persistent Identity storage and replace the sample JWT signing key before deployment.

Account reads always query Maxio. Enrollment also checks existing subscriptions and
sends deterministic [uniqueness tokens](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention)
on both writes. After a timeout or an unconfirmed conflict, check the account and retry
the same handle. Canceled, expired and failed signups allow a fresh enrollment.

Run `dotnet test tests/PublicApiIntegrationTests` for offline tests using a simulated
billing server and the real JWT authentication flow.

