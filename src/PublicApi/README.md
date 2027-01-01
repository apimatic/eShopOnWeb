# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Recurring subscriptions

The three subscription endpoints require a PublicApi bearer token. Basket and order checkout are independent.

| Request | Result |
| --- | --- |
| `GET /api/subscription-plans` | `plans` contains available products with a handle, name, price in cents, currency, interval and interval unit. Archived products and plans requiring card capture are excluded. |
| `POST /api/subscriptions` | Send only `{"productHandle":"<handle from plans>"}`. Returns `subscription` with the plan, ID, state and nullable `nextBillingDate`. New enrollments return 201. Replays return 200. |
| `GET /api/my-subscriptions` | `subscriptions` contains the caller's current Maxio records for the configured family. A shopper without a Maxio customer gets an empty array. |

The API looks up the Identity account from the validated JWT. The Maxio customer reference uses the Identity user ID. New customers use the account email and the display name “eShop Shopper” because the sample has no first or last name fields. Enrollments use invoice billing with remittance on Relationship Invoicing sites and invoice collection on legacy sites. No card is charged.

The API reuses any existing subscription for the same shopper and handle, including an ended subscription. Reactivation is a separate operation. It serializes concurrent requests for a shopper locally and supplies deterministic Maxio uniqueness tokens across instances. After a conflict or uncertain outcome, check `my-subscriptions` before retrying the same handle. Maxio remains the source of billing state. In-memory Identity generates new shopper IDs on restart, so keep the host running throughout verification. Use persistent Identity storage and secure the reference app's sample JWT signing key and demo accounts before deployment.

### Sandbox verification in PowerShell

1. From the repository root, populate PublicApi user-secrets once from the sandbox environment. The API also reads the three environment variables as fallbacks. The optional `Maxio:BaseUrl` setting overrides subdomain routing and preserves a base path. Use HTTPS for remote hosts.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
   ```

2. Start the API with the assigned launch profile.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In another PowerShell window, authenticate and inspect the plans. Use the HTTPS port printed at startup if the port block variable is unavailable.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
   $auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $login
   $headers = @{ Authorization = "Bearer $($auth.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

4. Enter a listed handle. This step creates a real sandbox enrollment and submits it twice to verify duplicate prevention. Both responses should show the same ID. The account should show one matching subscription.

   ```powershell
   $handle = Read-Host 'Plan handle'
   $body = @{ productHandle = $handle } | ConvertTo-Json
   1..2 | ForEach-Object {
     $result = Invoke-WebRequest "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body
     $result.StatusCode
     ($result.Content | ConvertFrom-Json).subscription | ConvertTo-Json
   }
   (Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions | ConvertTo-Json
   ```

The integration tests use a local HTTP handler with synthetic records. Run `dotnet test tests/PublicApiIntegrationTests -p:LibraryRestore=false` to skip the storefront's unrelated client library download.

Maxio Billing API references include [authentication](https://ahshaikh.mintlify.app/introduction/authentication), [signup and collection methods](https://ahshaikh.mintlify.app/core-concepts/subscription-signup), [creating subscriptions](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription) and [duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention).

