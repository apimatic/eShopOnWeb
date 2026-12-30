# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio Advanced Billing subscriptions

PublicApi authenticates shoppers with bearer tokens from `POST /api/authenticate`. The basket and checkout are independent. Use a Maxio test site with Relationship Invoicing enabled. Enrollment uses **remittance**. Maxio issues an invoice for manual payment on each billing cycle. An active subscription does not establish that an invoice has been paid.

### Run against the sandbox

1. From the repository root, import the sandbox settings into the existing PublicApi user-secrets store. Skip this step if already configured.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   With `Maxio:BaseUrl` unset, the client uses the US site URL derived from the subdomain. For a different region or proxy, configure the complete API base address in `Maxio:BaseUrl`. It takes precedence over the subdomain, including any path prefix. Only point it at a trusted service because it receives the API key. `MAXIO_ENVIRONMENT` describes the provisioned region. It is not a fifth configuration key.

2. Start PublicApi and leave it running during verification.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In another PowerShell window, sign in and inspect the family’s available plans. Use the HTTPS port from the PublicApi profile.

   ```powershell
   $api = 'https://localhost:17903/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   $catalog = Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   $catalog.plans | Format-Table
   ```

4. Select a handle returned above. This example selects Pro on the seeded site. Run the POST twice, then check the account.

   ```powershell
   $body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
   1..2 | ForEach-Object {
     Invoke-RestMethod "$api/subscriptions" -Method Post -ContentType application/json -Headers $headers -Body $body | ConvertTo-Json -Depth 5
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

   Expect `201` with `created: true` for a new enrollment, then `200` with `created: false` and the same subscription ID. Check `plan.priceInCents`, currency, interval, state and `nextBillingDate` in both responses. The next date is Maxio’s `next_assessment_at` with its UTC offset and can be null. Account prices use the subscription’s own `product_price_in_cents`, which can differ from today’s catalog price.

### Behavior and verification

- The catalog includes unarchived, card-free products with handles in the configured family. Missing handles return 400. Unknown or ineligible handles return 404 before any write. A rejected enrollment returns 422. Provider failures return 502, 503 or 504 without forwarding the provider body.
- Maxio’s customer reference contains the Identity user ID. New customers use the Identity email and the display name “eShop Shopper” because the sample account has no name fields. Reads never create customers. In-memory Identity creates new user IDs after restart, so earlier sandbox subscriptions remain in Maxio but belong to the previous identities. Use persistent Identity storage for continuity.
- An enrollment is unique per customer and product handle. Different handles are separate subscriptions. Repeating the request returns the existing state, including a canceled state. Re-enrollment and plan changes are outside this flow. After a timeout, check the account and retry the same handle. The client never blindly replays a POST.
- Run `dotnet test tests/PublicApiIntegrationTests` for offline tests with a substituted HTTP handler. The tests exercise bearer authorization, paging, family isolation, a base URL with a path prefix, concurrent submissions, conflict recovery, lost responses and live reads.

### Maxio contract sources

The implementation uses Maxio’s [official .NET SDK HTTP contract](https://github.com/maxio-com/ab-dotnet-sdk/tree/11.0.0/AdvancedBilling.Standard/Controllers) and the documentation for [family handles and pagination](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/models/list-products-for-product-family-input.md), [site currency](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/controllers/sites.md), [customer lookup and subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/controllers/customers.md), [enrollment](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/models/create-subscription.md), [subscription fields](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/models/subscription.md), [unique references](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions) and [payment collection methods](https://docs.maxio.com/getting-started/quick-start-guides/new-user-signups/create-subscriptions-inside-advanced-billing).

