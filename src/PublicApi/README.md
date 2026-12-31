# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi exposes three JWT bearer endpoints. This flow uses Maxio Advanced Billing for recurring invoices and leaves baskets and orders independent.

| Request | Result |
| --- | --- |
| `GET /api/subscription-plans` | `plans` contains unarchived, card-free products in the configured family. Each includes its handle, name, price in cents, currency and renewal interval. |
| `POST /api/subscriptions` with `{"productHandle":"<handle from plans>"}` | `subscription` includes the ID, plan, state and nullable `nextBillingDate`. Creation returns 201. An existing enrollment returns 200. |
| `GET /api/my-subscriptions` | `subscriptions` lists the caller's current Maxio records in that family. A shopper without a Maxio customer gets an empty list. |

### Verify in the sandbox

1. From the repository root in PowerShell, load the sandbox credentials into PublicApi's local user-secrets store once. The app reads the `Maxio` configuration section. An optional `Maxio:BaseUrl` overrides the derived site address and can include a proxy path. Only point it at a trusted destination because it receives the API key. Use HTTPS for remote hosts.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

2. Check the HTTPS development certificate and run the API. The PublicApi launch profile sets Development and the assigned ports. When only a newer runtime is installed, enable major version roll-forward.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In another PowerShell session, authenticate and list plans. Use the HTTPS port printed at startup if your profile differs.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json `
       -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

4. Choose Pro in the demo catalog and submit twice. This creates a real sandbox enrollment. Expect the same ID in both responses and one matching account entry. Stop the API with Ctrl+C.

   ```powershell
   $plan = $plans | Where-Object name -EQ 'Pro Plan'
   $body = @{ productHandle = $plan.handle } | ConvertTo-Json
   1..2 | ForEach-Object {
       $result = Invoke-WebRequest "$api/subscriptions" -Method Post -Headers $headers `
           -ContentType application/json -Body $body
       $result.StatusCode
       $result.Content
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

The in-memory provider generates fresh Identity IDs at startup. A restart requires signing in again and can create another sandbox customer. Use persistent Identity storage and replace the reference app's sample JWT signing key and demo credentials before deployment.

### Billing behavior and sources

- [Authentication](https://developers.maxio.com/http/getting-started/authentication), [site settings](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/sites/read-site) and [family products](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/product-families/list-products-for-product-family) determine the catalog and currency. Enrollment validates the product handle against that catalog before writing.
- The bearer token identifies the Identity user. [Customer lookup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/read-customer-by-reference) and [creation](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/create-customer) use a unique reference derived from that user's ID. Identity has no personal names, so the required name fields use “eShop Shopper” and the email comes from the account.
- [Subscription creation](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription) uses manual invoice collection. An active subscription does not imply a paid invoice. [Customer subscriptions](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/list-customer-subscriptions) supply the [enrolled price and next assessment](https://developers.maxio.com/http/advanced-billing-api/models/structures/subscription). The next assessment may be a payment retry.
- Each shopper can enroll once per product handle. Replays return the existing state, including a canceled or expired state. Reactivation is outside this flow. A per-process lock serializes concurrent requests. Stable [Maxio duplicate prevention tokens](https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention) protect writes across instances sharing credentials for at least an hour. After ambiguous failures the API reads back the record. A 409 means the result is still unconfirmed. Check the account before retrying.

Run `dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionEndpointTests` to exercise the endpoints against a simulated Maxio HTTP handler without making any sandbox writes.

