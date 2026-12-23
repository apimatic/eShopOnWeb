# Subscription billing

PublicApi exposes JWT-protected `GET /api/subscription-plans`, `POST /api/subscriptions`, and `GET /api/my-subscriptions`. Maxio is the source of the catalog, subscription state, recurring price, currency, and next billing date. A signup supplies `productHandle`, `firstName`, and `lastName`; the authenticated account supplies the email and customer identity. Only products in the configured family can be purchased. Products requiring a payment method are displayed but cannot be purchased by this cardless flow.

A successful signup creates an invoice-based subscription: `remittance` on Relationship Invoicing sites and `invoice` on legacy sites. Plans and subscription responses show the collection method. Plans also expose the catalog's setup charge, trial, expiration, and tax fields so a client can present the terms before signup. This creates a recurring billing obligation on a live site; use a sandbox for testing. Currency and collection method come from the Maxio site. These endpoints do not record metered usage.

## Local sandbox verification (PowerShell)

1. Set `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` in your environment. Select a sandbox site, and check its test status in Maxio. Store the settings outside the repository in PublicApi user-secrets:

   ```powershell
   dotnet user-secrets set Maxio:ApiKey $env:MAXIO_API_KEY --project src/PublicApi
   dotnet user-secrets set Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
   dotnet user-secrets set Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
   ```

   These environment variables are also read directly. To use a different API base address, set `Maxio__BaseUrl` or the `Maxio:BaseUrl` user secret; otherwise the API uses `https://{subdomain}.chargify.com/`. The base override can include a path. Use HTTPS except for local test doubles.

2. Trust the ASP.NET development certificate if necessary, then start PublicApi:

   ```powershell
   dotnet dev-certs https --check --trust
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In another PowerShell window, get a token and browse plans:

   ```powershell
   $api = 'https://localhost:54923/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' -Body (@{ username='demouser@microsoft.com'; password='Pass@word1' } | ConvertTo-Json)
   $headers = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   ```

4. Choose a plan with `requiresPaymentMethod` false. For the supplied sandbox, `eshop-pro` and `basic-plan` are examples. Subscribe and inspect the account:

   ```powershell
   $body = @{ productHandle='eshop-pro'; firstName='Demo'; lastName='Shopper' } | ConvertTo-Json
   Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
   ```

   Both POSTs return the same subscription ID; the account response shows its Maxio state, recurring price and next billing date. A different authenticated account cannot see it. Use Ctrl+C to stop the host.

In-memory mode is strictly for development: all identities and enrollment reservations disappear on restart, and newly seeded identities get new IDs. Restarting can create another Maxio customer and subscription for the same demo email. For durable deployments use the existing SQL Server catalog and identity databases, retain both databases across restarts, and apply the catalog migration. The normal catalog seeding process applies migrations on startup. All PublicApi instances must share the same catalog database.

## Operations and security

The database reserves one enrollment per user, Maxio site, family, and plan before sending the subscription request. SQL Server enforces that reservation across app instances. Each reservation has a random Maxio subscription reference and uniqueness token. Retrying a completed enrollment reads the current subscription from Maxio. An ambiguous outcome is looked up by reference; if it cannot be found, the endpoint returns 409 and never automatically posts another subscription. One subscription per user and plan is supported, including after cancellation; resubscription and plan changes require a separate workflow.

For a persistent 409, an operator should inspect the reservation reference in `SubscriptionEnrollments`, search Maxio for that reference, and investigate with Maxio support if the outcome remains uncertain. A 404 alone does not prove that an in-flight or ambiguous creation cannot complete. Only after confirming no subscription was or can be created should an operator remove that reservation to permit a new attempt. Maxio's uniqueness tokens have a limited retention period and are not response-replaying idempotency keys. Do not delete reservations as routine retry handling.

Production must set a unique, secret `Jwt:Key` of at least 32 UTF-8 bytes, provision real identity users, and use HTTPS. PublicApi refuses to start outside Development without a configured key and does not create the demo accounts there. Development retains the reference app's public demo JWT key and passwords; never use those credentials or in-memory databases in production. The existing reference app also has dependency audit warnings that must be addressed before production deployment. Configure Maxio secrets through a secure provider, rotate them as needed, and restrict access to the billing site and database.

Maxio API sources: [authentication](https://developers.maxio.com/http/getting-started/authentication), [pagination](https://developers.maxio.com/http/getting-started/about-the-api/list-operations), [duplicate prevention](https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention), [site details](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/sites/read-site), [family products](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/product-families/list-products-for-product-family), [customer creation](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/create-customer), [customer lookup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/read-customer-by-reference), [subscription creation](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), [subscription lookup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/find-subscription), [subscription list](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/list-subscriptions), and [subscription fields](https://developers.maxio.com/http/advanced-billing-api/models/structures/subscription).
