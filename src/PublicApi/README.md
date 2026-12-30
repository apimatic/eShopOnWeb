# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify subscription billing in the sandbox

1. From the repository root, save the supplied sandbox settings to PublicApi's .NET user-secrets store.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

2. Start PublicApi in Development. On the assigned machine this uses the HTTPS port from the PublicApi launch profile.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `/swagger` on the PublicApi HTTPS URL. Call `POST /api/authenticate` with `demouser@microsoft.com` and `Pass@word1`, then enter `Bearer <token>` under **Authorize**.
4. Call `GET /api/subscription-plans` and copy a plan's `handle`. Send `{ "planHandle": "<handle>" }` to `POST /api/subscriptions`. The `201` response contains the subscription ID, plan, recurring price in cents, currency, Maxio state, and next billing date.
5. Submit the same request again. It returns `200` with the same subscription ID. Call `GET /api/my-subscriptions` to see it in the account. Call the account endpoint with a bearer token for a different user to verify account isolation.

Maxio owns the recurring invoices and subscription state. Signup uses manual remittance for cardless plans. Each eShop identity can create one subscription per plan through this signup endpoint. Repeating signup returns the existing record and its current Maxio state. With the in-memory Identity database, a restart creates new IDs for the seeded demo accounts. Use a persistent Identity database to keep the same account linkage across restarts.

For another site or catalog, set the same `Maxio:` keys. The app derives the Advanced Billing base address from `Maxio:Subdomain` unless `Maxio:BaseUrl` is supplied. Outside Development, billing requires a private `Jwt:SigningKey` of at least 32 bytes. Set the same key on any eShop host issuing JWTs for PublicApi.

Maxio's API contract covers [authentication and site configuration](https://developers.maxio.com/http/getting-started/authentication), [product families](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/controllers/product-families.md), [product lookup](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/controllers/products.md#read-product-by-handle), [customer references and account listing](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/controllers/customers.md), and [subscription creation and lookup](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/controllers/subscriptions.md).

