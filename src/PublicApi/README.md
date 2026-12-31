# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi reads the subscription catalog and account state from Maxio Advanced Billing. The catalog lists active products in the configured family that support cardless signup. Signup uses Maxio's `remittance` collection method on a Relationship Invoicing site. Maxio invoices the recurring charge for payment separately.

The integration identifies each Maxio customer by the shopper's ASP.NET Identity ID and each enrollment by that ID and the plan handle. Maxio enforces unique references for both records. A repeat signup returns the existing subscription and its current state. Cancellation and reactivation can be managed in Maxio. With the in-memory Identity database, restarting the app recreates the demo accounts with new IDs. A persistent Identity database preserves account IDs across restarts.

### Verify against the sandbox

1. From the repository root, copy the sandbox environment variables into PublicApi's .NET user-secrets. The optional `Maxio:BaseUrl` setting overrides the derived site address and can include an API path prefix.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

2. Start PublicApi with the Development launch profile and an in-memory database. The .NET 8 ASP.NET Core runtime or a compatible installed runtime is required.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `/swagger` on the HTTPS address printed by PublicApi. Call `POST /api/authenticate` with `demouser@microsoft.com` and `Pass@word1`. Use Swagger's **Authorize** button to enter `Bearer ` followed by the returned token.
4. Call `GET /api/subscription-plans` and confirm Pro at $299.00 per month and Basic at $29.00 per month. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. The first call returns `201` with the subscription ID, plan, recurring price, state, and next billing date. Repeat it in the same run and expect `200` with the same ID.
5. Call `GET /api/my-subscriptions` and confirm the same subscription is listed. Authenticate as `admin@microsoft.com` with the demo password and confirm that account has its own list. Calls without a bearer token return `401`.

### Maxio contract

- Maxio's official SDK documents Basic authentication, the site currency, and product-family lookup by handle. [Authentication](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27875553be321a6a033c4b2b7bc2cad89ad/README.md#request-example) · [Site API](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27875553be321a6a033c4b2b7bc2cad89ad/doc/controllers/sites.md) · [Product families](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27875553be321a6a033c4b2b7bc2cad89ad/doc/controllers/product-families.md#list-products-for-product-family)
- Maxio documents customer reference lookup, creating subscriptions by product handle, subscription reference lookup, and listing subscriptions by customer ID. [Customers](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/read-customer-by-reference) · [Create subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription) · [Find subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/find-subscription) · [List subscriptions](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/list-subscriptions)

