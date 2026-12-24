# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi calls Maxio Advanced Billing directly. Basket, order and checkout are unchanged. Use a sandbox site with invoice-based collection (remittance) and products that do not require card capture. Enrollment creates a recurring subscription, not a card payment.

| Configuration | Fallback environment variable |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional absolute API base instead of subdomain routing. Use HTTPS; HTTP is accepted only for loopback tests. |

Set the first three in the PublicApi user-secrets store for Development. To import them from a provisioned environment without passing credentials as command-line arguments, run this from the repository root in PowerShell:

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

### Verify from the repository root

1. In PowerShell, start the API with the PublicApi launch profile. Use the HTTPS address printed at startup.

   ```powershell
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In a second PowerShell, authenticate and list available plans. Use the **PublicApi JWT**, not the Web cookie.

   ```powershell
   $base = ((Get-Content src/PublicApi/Properties/launchSettings.json -Raw | ConvertFrom-Json).profiles.PublicApi.applicationUrl -split ';')[0]
   $login = Invoke-RestMethod "$base/api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   (Invoke-RestMethod "$base/api/subscription-plans" -Headers $headers).plans
   ```

3. Choose a returned handle. Repeat the same POST to verify the same subscription ID, then check the live account view.

   ```powershell
   $body = @{ productHandle = (Read-Host 'Plan handle') } | ConvertTo-Json
   1..2 | ForEach-Object {
     Invoke-RestMethod "$base/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body | ConvertTo-Json -Depth 5
   }
   Invoke-RestMethod "$base/api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

The first enrollment returns `201`; a replay returns `200`. Prices are integer cents per `interval` / `intervalUnit`. `nextBillingAt` is Maxio's next assessment timestamp, nullable when no assessment is scheduled. An unknown or unavailable plan returns `404` before any write. A `409` or `5xx` is not proof of a failed enrollment: check the account before retrying.

### Ownership and operations

- The verified JWT identifies the Identity user. Maxio's unique customer reference is `eshop-` plus that user's immutable ID, never the email. Identity supplies the email but has no name fields, so billing uses the display name “eShop Shopper”. Recreating the in-memory database gives demo accounts new IDs; use persistent Identity storage outside development.
- The account view reads Maxio directly. There is one enrollment per user and product handle in the configured family. Replays return the current state even for an ended subscription; they do not reactivate it. Same-user requests are serialized locally. Deterministic [uniqueness tokens](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) protect concurrent writes across instances; uncertain writes are reconciled by reading the customer/subscriptions, not blindly resubmitting.
- Before production deployment replace the reference app's demo JWT signing key and seeded accounts. Keep the provider key server-side. Configure only trusted base URLs, and account for the site-wide concurrency limit if scaling to multiple API instances.
- `dotnet test tests/PublicApiIntegrationTests` uses a simulated HTTP provider, not sandbox credentials. See Maxio's [family products](https://ahshaikh.mintlify.app/api-reference/product-families/list-products-for-product-family), [customer lookup](https://ahshaikh.mintlify.app/api-reference/customers/read-customer-by-reference), [signup](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription), and [customer subscriptions](https://ahshaikh.mintlify.app/api-reference/customers/list-customer-subscriptions) contracts.

