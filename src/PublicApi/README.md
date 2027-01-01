# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Use PublicApi's bearer token for all three routes. The basket and checkout are independent.

| Method and route | Result |
| --- | --- |
| `GET /api/subscription-plans` | `plans` contains unarchived, card-free products with a handle in the configured family. Prices are in cents, with currency, interval and interval unit. |
| `POST /api/subscriptions` | Send only `{"productHandle":"<handle from plans>"}`. Returns `subscription` with its ID, plan, state and next billing date. A new enrollment returns 201. A repeat returns 200 with the existing enrollment. |
| `GET /api/my-subscriptions` | `subscriptions` contains the caller's current Maxio records for this family, including historical states. No customer gives an empty list. |

### Run against the sandbox

From the repo root in PowerShell, provision the three settings once if they are not already in PublicApi's user-secrets.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

`Maxio:BaseUrl` optionally replaces the site URL, including any path prefix. Use HTTPS with a trusted host. Plain HTTP is accepted only on loopback. For deployments supply the same keys through a secure configuration provider. Keep credentials out of source control.

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell window, use the HTTPS origin printed at startup. On this machine the PublicApi profile uses the fourth port in the assigned block.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$handle = Read-Host 'Enter a productHandle from the table'
$body = @{productHandle=$handle} | ConvertTo-Json
1..2 | ForEach-Object {
    $result = Invoke-RestMethod "$api/subscriptions" -Method Post -ContentType application/json -Headers $headers -Body $body
    $result.subscription | ConvertTo-Json -Depth 4
}
(Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions | ConvertTo-Json -Depth 4
```

Both responses should have the same ID. The account list should contain a single enrollment for that plan on a fresh account. This creates a real sandbox customer and subscription. Restarting the in-memory host generates new Identity IDs, so verify within one run. Maxio records survive a restart. Use persistent Identity storage and replace the reference app's demo credentials and JWT signing key before production use.

### How enrollment works

* The JWT carries the Identity user ID. The server loads that account's email and uses an app-prefixed Identity ID as the unique Maxio customer reference. Identity has no personal name fields, so new customers use the display name “eShop Shopper”.
* Card-free enrollment uses remittance. Maxio generates invoices and no card is charged automatically. The recurring price comes from the subscription's product version. The next billing date uses the next assessment, falling back to the current period end if present.
* Shopper requests are serialized locally. Across instances, deterministic Maxio uniqueness tokens protect both creates during Maxio's 60-minute duplicate window. Each attempt checks Maxio first. Only canceled, expired or failed signups allow a new enrollment for the same handle. Different plans may coexist.
* A 409 means the earlier result is still unconfirmed. After a timeout or provider failure, read the account and retry with the same handle. A 422 indicates a rejected signup. A 503 can indicate throttling or missing configuration. The client pauses for two minutes after a Maxio 429 and permits up to four concurrent calls per process.
* Run `dotnet test tests/PublicApiIntegrationTests` for in-process API tests with a simulated billing server. They require no sandbox credentials.

Maxio references from the billing documentation include [authentication](https://ahshaikh.mintlify.app/introduction/authentication), [family products](https://ahshaikh.mintlify.app/api-reference/product-families/list-products-for-product-family), [customer references](https://ahshaikh.mintlify.app/api-reference/customers/read-customer-by-reference), [subscription signup](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription), [customer subscriptions](https://ahshaikh.mintlify.app/api-reference/customers/list-customer-subscriptions) and [duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention).

