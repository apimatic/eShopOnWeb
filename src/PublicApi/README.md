# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio recurring subscriptions

Subscriptions are independent of the basket and order flow. Maxio owns the billing records and their current state; the API does not copy them into the catalog database.

### Configure and run the sandbox

1. From the repository root in PowerShell, import the supplied sandbox environment variables into PublicApi's development user-secrets. Don't commit values or run `user-secrets list` in shared logs.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets --project src/PublicApi set
   ```

   `MAXIO_ENVIRONMENT` describes the provisioned site; Advanced Billing does not use a separate sandbox host suffix. Use the credentials for a site in Maxio test mode. The API uses `https://{Subdomain}.chargify.com/` by default. Set the optional `Maxio:BaseUrl` to override the entire base address (including a path prefix); it takes precedence over `Subdomain`. Use HTTPS, or HTTP only for a loopback test server.

2. Check the trusted development certificate and run PublicApi on the HTTPS port assigned to its launch profile. If you lack SQL Server LocalDB, use the in-memory database:

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

   On a machine with only a newer major ASP.NET Core runtime, set `$env:DOTNET_ROLL_FORWARD = 'Major'` before running. The launch output gives the URL. Use only your assigned port block.

3. In another PowerShell window, log in to **PublicApi**, not the cookie-authenticated storefront. Use the HTTPS URL from step 2:

   ```powershell
   $api = 'https://localhost:<PublicApi HTTPS port>'
   $login = Invoke-RestMethod "$api/api/authenticate" -Method Post -ContentType 'application/json' `
       -Body (@{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json)
   $headers = @{ Authorization = "Bearer $($login.token)" }
   ```

4. Browse and enroll by handle, then check the account:

   ```powershell
   Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers
   $request = @{ planHandle = 'eshop-pro' } | ConvertTo-Json  # use a handle from your catalog
   $subscription = Invoke-RestMethod "$api/api/subscriptions" -Method Post -Headers $headers `
       -ContentType 'application/json' -Body $request
   $subscription
   Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers
   ```

   The seeded Pro plan should show `29900` cents, `USD`, `active`, and a `nextBillingDate` from Maxio. Repeat the same POST: it returns the same subscription ID (`200` instead of the first enrollment's `201`). `basic-plan` can be subscribed to independently. A different shopper cannot see these subscriptions. Guests get `401`.

### Behavior and deployment

- The catalog is resolved by family handle, and shows non-archived plans that permit card-free signup in that family. An unknown or unavailable plan returns `404` before creating a customer. Prices, currency, billing state and dates come from Maxio. `nextBillingDate` represents Maxio's `next_assessment_at` and can be null.
- A paid signup without a card uses Maxio **Relationship Invoicing with remittance**: Maxio issues invoices instead of auto-charging a payment method. Configure the target site for this collection method. A plan merely having `require_credit_card=false` does not make a nonzero automatic signup work without a payment profile.
- Maxio references are derived from the immutable Identity user ID and, for an enrollment, the family and plan handles. Maxio rejects duplicate references; the API reconciles failed writes by looking up the same reference, without blindly retrying a POST. One account can enroll once per plan; repeating a POST returns the existing enrollment even after cancellation. This API does not implement resubscription, cancellation, or payment capture.
- The in-memory Identity store creates new user IDs on restart; sandbox subscriptions still exist in Maxio, but won't be attached to a newly created local identity. Use a persistent shared Identity store for a deployment.
- If a concurrent request encounters a Maxio signup still in progress, the API briefly checks for confirmation; if still pending, it returns `202` with the current state and `/api/my-subscriptions` as the status URL.
- Outside Development, billing requires a private `Jwt:SigningKey` (at least 32 bytes; use a randomly generated secret). Set the same key in Web if it issues JWTs for the Blazor admin client. Set `SeedDemoUsers=false` in both hosts and remove any previously seeded demo accounts before enabling real billing.

Contract references: [Maxio authentication](https://developers.maxio.com/http/getting-started/authentication), [product-family catalog](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/AdvancedBilling.Standard/Controllers/ProductFamiliesController.cs), [customer creation/lookup/listing](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/AdvancedBilling.Standard/Controllers/CustomersController.cs), [subscription creation](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), [subscription lookup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/find-subscription), and [invoice collection settings](https://docs.maxio.com/billing/invoicing/settings/manage-invoices-settings).

