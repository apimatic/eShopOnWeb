# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify subscriptions against the Maxio sandbox

1. From the repository root, import the sandbox credentials into PublicApi's local user-secrets store and start the API with its launch profile.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet dev-certs https --check --trust
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. Open `https://localhost:22223/swagger`. Call `POST /api/authenticate` with the demo credentials below, then enter `Bearer <token>` in Swagger's **Authorize** dialog.

   ```json
   { "username": "demouser@microsoft.com", "password": "Pass@word1" }
   ```

3. Call `GET /api/subscription-plans`. Look for the Pro and Basic plans at 29900 and 2900 USD cents per month.
4. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect HTTP 201 with the plan, recurring price, subscription state, and next billing date. Repeat the same call and expect HTTP 200 with the same ID. If Maxio is still processing signup, HTTP 202 includes the pending subscription. Repeat the call or check the account once Maxio has finished processing.
5. Call `GET /api/my-subscriptions` and confirm the same ID appears. You can enroll in the Basic plan using `basic-plan` and see both records.

The API lists plans from the configured family that can be enrolled in without a payment method or address. Maxio issues invoices for these subscriptions. Each account can enroll once per plan, and retrying the same enrollment returns its existing record. Account associations use the Identity user ID, so restarting with the in-memory database creates new demo identities. [Maxio product families](https://ahshaikh.mintlify.app/api-reference/product-families/list-products-for-product-family) · [Duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention)

`Maxio:BaseUrl` optionally overrides the site URL, including any path prefix. PublicApi can generate a JWT signing key for one local process. Set `Jwt:SigningKey` to a shared, securely generated Base64 key of at least 32 decoded bytes when deploying multiple API instances or retaining tokens across restarts.

