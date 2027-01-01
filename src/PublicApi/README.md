# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The authenticated API exposes `GET /api/subscription-plans`, `POST /api/subscriptions` and `GET /api/my-subscriptions`. POST accepts `{ "productHandle": "..." }`. Plans requiring a payment method are omitted because this flow does not capture one. Plan prices are in cents in the site's currency; subscription prices are the actual recurring product price returned by Maxio. `nextBillingDate` is the end of the current billing period and can be null. A signup uses invoice/remittance collection according to the site's invoicing architecture: it creates an amount due, and does not collect a card payment. Review the price, trial, initial charge, tax and collection method before subscribing.

For this machine, the sandbox settings have been placed in PublicApi user-secrets. To repeat that setup without putting values in the repository:

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

`Maxio:BaseUrl` is an optional API base address override. Outside development, configure the `Maxio` section in the deployment secret store. `Jwt:SigningKey` must be a private random key of at least 32 bytes outside development; use the same key in Web if Web issues JWTs for PublicApi. For local development a random key has been placed in both projects' user-secrets. The built-in development-only fallback key is public and must never be used for a deployed system.

To verify in PowerShell, from the repository root:

1. Start the API, leaving this terminal open:

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another terminal, authenticate and browse plans:

   ```powershell
   $base = 'https://localhost:21883'
   $login = Invoke-RestMethod "$base/api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $auth = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$base/api/subscription-plans" -Headers $auth
   ```

3. Subscribe using a returned handle, then repeat the POST and compare its ID with the account list:

   ```powershell
   $body = '{"productHandle":"eshop-pro"}'
   Invoke-RestMethod "$base/api/subscriptions" -Method Post -Headers $auth -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$base/api/subscriptions" -Method Post -Headers $auth -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$base/api/my-subscriptions" -Headers $auth
   ```

Stop the API when finished. In-memory data, including seeded user IDs and enrollment reservations, disappears on restart. Use the persistent identity database and apply its migrations in a deployment; all API instances must share that database. A durable reservation permits one enrollment per account and plan, including after cancellation. A request whose outcome is unknown is never automatically resubmitted: the API returns 409 while its Maxio reference cannot be found. Operators should investigate the reservation's reference and creation time in `SubscriptionEnrollments` and reconcile it against Maxio before permitting a new signup. A 409 during an in-flight request can be retried to retrieve the resulting subscription.

The reference application's existing identity seed creates demo accounts with a public password. Remove or secure those accounts and disable demo seeding before deploying; the Web project also reports existing package vulnerability advisories during restore.

Maxio API references: [authentication](https://ahshaikh.mintlify.app/introduction/authentication), [products by family](https://ahshaikh.mintlify.app/api-reference/product-families/list-products-for-product-family), [customer references](https://ahshaikh.mintlify.app/api-reference/customers/create-customer), [subscription creation](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription), [duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention), and [site settings](https://ahshaikh.mintlify.app/api-reference/sites/read-site).

