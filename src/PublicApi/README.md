# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

The three routes require a PublicApi bearer token. Sign in again after upgrading so the token includes the Identity user ID. Subscription billing is independent of the basket and checkout.

| Route | Result |
| --- | --- |
| `GET /api/subscription-plans` | Available products in the configured family, excluding archived products and those requiring card capture. Prices are integer cents in the site's currency. |
| `POST /api/subscriptions` | Send `{"productHandle":"<handle from the list>"}`. Returns the subscription with HTTP 201 for a new enrollment or 200 for an existing one. |
| `GET /api/my-subscriptions` | Live subscription history for this shopper and family. Returns an empty array before signup. |

### Verify in PowerShell

1. From the repository root, use the existing PublicApi user-secrets. On a fresh machine with the sandbox environment variables, import them once.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   The three named environment variables also serve as fallbacks when the corresponding settings are absent. An optional `Maxio:BaseUrl` replaces the derived site URL, including any path prefix. Use HTTPS or a loopback HTTP test server. The site determines the billing environment. `MAXIO_ENVIRONMENT` is metadata only.

2. Start PublicApi on its assigned HTTPS port.

   ```powershell
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In another PowerShell window, sign in and inspect the plans. Use the HTTPS address printed by the host if the launch profile has changed.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   $plans = Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   $plans | Format-Table
   ```

4. Enroll twice in the same sandbox plan and compare the returned IDs with the account list.

   ```powershell
   $plan = $plans | Where-Object name -eq 'Pro Plan'
   $body = @{ productHandle = $plan.productHandle } | ConvertTo-Json
   1..2 | ForEach-Object {
     Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 4
   ```

   Expect one subscription with the same ID, recurring price, state and next billing timestamp. Stop the host with Ctrl+C. The in-memory Identity store generates new user IDs at restart. Previous subscriptions remain in Maxio and belong to the previous IDs. Use persistent Identity storage outside development.

### Billing behavior

- [Maxio authentication](https://developers.maxio.com/http/getting-started/authentication) uses Basic authentication. [Family products](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/product-families/list-products-for-product-family) are resolved by handle. [Site data](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/sites/read-site) supplies currency and invoicing mode.
- The server [looks up](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/read-customer-by-reference) or [creates](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/create-customer) a customer using a unique reference derived from the Identity ID. Identity lacks first and last names, so the required name fields use the email local part and “Shopper”.
- [Signup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription) uses recurring invoices with remittance collection on Relationship Invoicing sites and invoice collection on legacy sites. No card is charged automatically. The [subscription](https://developers.maxio.com/http/advanced-billing-api/models/structures/subscription) supplies its own contracted price and `next_assessment_at` (nullable, including when there is no scheduled payment).
- Each shopper can have one current enrollment per handle. A canceled, expired or failed signup permits a fresh enrollment. Maxio's [duplicate prevention](https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention) guards concurrent writes. After a timeout or conflict the API checks [customer subscriptions](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/list-customer-subscriptions) again. A 409 means the outcome is unconfirmed. Check the account before retrying. A 422 indicates a rejected enrollment, and 502/503 indicate billing response or availability problems.

