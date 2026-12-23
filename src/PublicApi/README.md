# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscriptions in the sandbox

1. From the repository root, load the sandbox settings into PublicApi user-secrets. The app derives its HTTPS API address from `Maxio:Subdomain`. Set `Maxio:BaseUrl` separately if your site uses a different API base address.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

2. Start PublicApi in Development with the in-memory store. Use the HTTPS URL printed by the host and keep it running through the verification.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In a second shell, sign in as the seeded shopper and browse the cardless plans. Set `$api` to the HTTPS URL from step 2.

   ```powershell
   $api = 'https://localhost:55083'
   $login = Invoke-RestMethod "$api/api/authenticate" -Method Post -ContentType 'application/json' `
     -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers
   ```

4. Subscribe, repeat the same request, then read your account. A new enrollment returns `201`. The repeat returns `200` with the same Maxio subscription `id`. The account response includes the plan, price in cents, currency, state, and `nextBillingAt` from Maxio. Use `basic-plan` to try the alternate seeded plan.

   ```powershell
   $body = '{"planHandle":"eshop-pro"}'
   Invoke-WebRequest "$api/api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' -Body $body
   Invoke-WebRequest "$api/api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers
   ```

The API uses invoice collection for cardless enrollment. One Maxio customer reference is derived from the eShop account ID, and one subscription reference is derived per account and plan handle. A repeat returns the current subscription, including its current state if it has since ended. In-memory demo account IDs are recreated on restart. Maxio keeps the original sandbox enrollments.

For a deployed app, use a persistent Identity store and set `Authentication:JwtSigningKey` to a deployment-specific secret of at least 32 random bytes. Set the same key on PublicApi and any Web host that issues its tokens. The sandbox commands use the reference app's demo credentials and signing key.

## Maxio contract

- The integration reads the site currency and collection architecture, then lists products by family handle with pagination. [Read site](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/sites.md#read-site) · [List products for product family](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/product-families.md#list-products-for-product-family)
- It looks up and creates customers by unique reference, then reads subscriptions through that customer's ID. [Maxio customer endpoints](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md)
- It creates subscriptions by product handle with invoice collection, recovers by subscription reference, and uses Maxio's recurring product price and next assessment timestamp. [Subscription endpoints](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/subscriptions.md) · [Create subscription fields](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/create-subscription.md) · [Subscription response fields](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/subscription.md)

