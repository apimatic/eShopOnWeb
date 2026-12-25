# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

The subscription API is separate from the basket and order flow. It requires a PublicApi bearer token obtained from `POST /api/authenticate`; a storefront cookie does not authenticate these routes.

### Verify against the sandbox

1. Load your sandbox credentials into PublicApi user secrets. In PowerShell, from the repository root:

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi/PublicApi.csproj
   ```

   By default the API uses `https://{Subdomain}.chargify.com/`. Set `Maxio:BaseUrl` to use a different API base URI (for example, an EU site). If the URI has a path prefix, use a trailing `/` so relative API paths resolve within it. Do not commit settings values. Outside `Production` the integration verifies `site.test` before using the site. Unconfigured billing returns `503` without disabling the rest of the app.
2. With the HTTPS development certificate trusted, start PublicApi on a port in your assigned block. This example uses the port from the PublicApi profile when running with the task's port assignment:

   ```powershell
   dotnet dev-certs https --check --trust
   $env:ASPNETCORE_ENVIRONMENT = 'Development'
   $env:UseOnlyInMemoryDatabase = 'true'
   $port = [int]$env:APP_PORT_BLOCK_BASE + 3
   dotnet run --project src/PublicApi --no-launch-profile --urls "https://localhost:$port"
   ```

3. Open `/swagger` on that HTTPS address. Call `POST /api/authenticate` with `demouser@microsoft.com` and the app's demo password (`Pass@word1`), then authorize Swagger with `Bearer <token>`.
4. Call `GET /api/subscription-plans`; check that Pro and Basic show `29900` and `2900` respectively, with monthly intervals and `USD`. Only unarchived products from the configured family that do not require a payment profile are listed.
5. Call `POST /api/subscriptions` with a plan handle returned above. Maxio requires first and last name when creating the billing customer; on later enrollments for the same account, only `planHandle` is needed. The email and account identity always come from the authenticated account.

   ```json
   { "planHandle": "eshop-pro", "firstName": "Sandbox", "lastName": "Shopper" }
   ```

6. Expect `201` with the plan, recurring base price (in Maxio minor units), currency, state, and `nextBillingAt` (Maxio's next scheduled billing attempt). Repeat or send two overlapping POSTs: an existing enrollment returns `200` with the same subscription ID. `GET /api/my-subscriptions` reads the current records from Maxio; a different shopper cannot retrieve them. Maxio invoices the shopper using remittance collection; this does **not** charge a card or mark the invoice paid.

Run the isolated regression tests without sandbox calls with `dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionFlowTests`.

### Deployment and behavior

- Use a persistent ASP.NET Identity database. Site-unique Maxio references derived from the immutable Identity user ID and the plan handle make customer and enrollment writes idempotent across app instances. A second request for the same plan returns the existing record, even after cancellation; this API does not handle reactivation. Recreating an in-memory user after restart gives that user a new ID, and will not link to previous sandbox subscriptions.
- Use a Maxio site with Relationship Invoicing enabled and plans that do not require a payment profile. Subscriptions created by this API use the site's default currency. Prices shown here are recurring product prices, not invoice totals or usage charges. `nextBillingAt` can be null when no assessment has been scheduled, such as during pending enrollment.
- For production billing, configure `Authentication:JwtSigningKey` (a securely generated Base64 secret of at least 32 bytes) on PublicApi and on Web if it issues tokens or shares the Identity database. Billing refuses to run outside Development with the public demo key. Disable or remove any previously seeded demo accounts before deploying. With a configured key, neither host seeds demo users outside Development.

### Maxio contract references

- [Basic authentication](https://developers.maxio.com/http/getting-started/authentication), [site metadata](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/sites/read-site), [product family listings](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/product-families/list-products-for-product-family)
- [Create Customer](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/create-customer), [customer lookup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/read-customer-by-reference)
- [Create Subscription request model](https://github.com/maxio-com/ab-ruby-sdk/blob/main/doc/models/create-subscription.md), [reference uniqueness](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions#re-run-an-import-file), [subscription lookup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/find-subscription), [filtered subscription listing](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/list-subscriptions), [subscription response model](https://github.com/maxio-com/ab-ruby-sdk/blob/main/doc/models/subscription.md), [remittance invoicing](https://docs.maxio.com/billing/invoicing/settings/manage-invoices-settings)

