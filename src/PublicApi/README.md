# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify subscription billing

1. Supply the credentials for a Maxio test site. From the repository root in PowerShell, load the settings into PublicApi user-secrets.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi | Out-Null
   ```

   The optional `Maxio:BaseUrl` setting overrides the subdomain-derived API address.

2. Start PublicApi with the in-memory database. The PublicApi launch profile uses the assigned HTTPS port. Open its `/swagger` page.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In Swagger, send `{"username":"demouser@microsoft.com","password":"Pass@word1"}` to `POST /api/authenticate`. Copy the response token and authorize with `Bearer <token>`.
4. Call `GET /api/subscription-plans`. The seeded catalog should include `eshop-pro` at 29900 USD cents per month and `basic-plan` at 2900 USD cents per month. Plans that require a payment method are excluded.
5. Send `{"planHandle":"eshop-pro"}` to `POST /api/subscriptions`. Expect `201` with the plan, price, subscription state, and next billing date. Repeat the same request and expect `200` with the same Maxio subscription ID. A concurrent request may return `409` while the first enrollment is being confirmed.
6. Call `GET /api/my-subscriptions` with the same token and confirm that the subscription appears. The in-memory identity database recreates the demo user on restart, so a new run has a new Maxio customer reference for that user.

Signup uses invoice billing for the plans available without a payment method. The account endpoint reads subscription details directly from Maxio. The app reserves each user and plan combination before sending an enrollment, so a request whose outcome is uncertain can be checked by retrying without creating duplicate subscriptions.

For a deployment, configure a shared, deployment-specific `Jwt:SigningKey` of at least 32 bytes in the secret store for PublicApi and Web when both issue tokens. Use the SQL Server identity database and apply the `AppIdentityDbContext` migrations to retain users and enrollment reservations across restarts. After a persistent `409`, check the reservation's `Reference` against the documented Maxio subscription lookup before considering whether to clear it. Keep the reservation until you can verify that the original create has finished and Maxio has no matching subscription.

[Maxio authentication](https://ahshaikh.mintlify.app/introduction/authentication) · [Product family plans](https://ahshaikh.mintlify.app/api-reference/product-families/list-products-for-product-family) · [Create subscription](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription) · [Find subscription by reference](https://ahshaikh.mintlify.app/api-reference/subscriptions/find-subscription)

