# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi offers cardless subscriptions through Maxio Advanced Billing. It lists available cardless products in the configured family, creates an invoice-based subscription, and reads the subscriber's current plan, recurring price, state, and next billing date from Maxio.

| Endpoint | Result |
| --- | --- |
| `GET /api/subscription-plans` | `plans` with plan handles, prices in cents, currency, and billing intervals |
| `POST /api/subscriptions` | Send `{ "planHandle": "eshop-pro" }`. Returns `201` for a new subscription or `200` with the existing subscription for the same account and plan. A subscription still processing in Maxio returns `202`. |
| `GET /api/my-subscriptions` | `subscriptions` for the signed-in account in the configured family |

Maxio enforces a unique customer reference per eShop account and a unique subscription reference per account and plan. The same plan request returns the existing subscription, including its current state. A shopper can subscribe to a different plan separately. Keep Identity data in a persistent database across app restarts to retain the same shopper IDs. The in-memory demo reseeds new shopper IDs on restart.

### Verify against the sandbox

1. From the repository root, import the sandbox environment values into PublicApi's local user-secrets. The optional `Maxio:BaseUrl` points directly to an alternate API base when supplied. Otherwise PublicApi uses `https://{Subdomain}.chargify.com`.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

2. Start PublicApi and open `/swagger` on the HTTPS URL printed by the host.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In Swagger, call `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. Copy the response's `token` into **Authorize** with the `Bearer ` prefix. Obtain a fresh token if you signed in before the update.
4. Call `GET /api/subscription-plans`. Verify that Basic and Pro appear with `2900` and `29900` USD cents per month. Submit `{"planHandle":"eshop-pro"}` to `POST /api/subscriptions`. Expect `201`, `active`, and a `nextBillingDate`.
5. Repeat the POST. Expect `200` and the same subscription ID. Call `GET /api/my-subscriptions` to see the subscription on that account. Authenticate as `admin@microsoft.com` with the same demo password and call the account endpoint with that token to check it has no subscriptions.

Maxio API references for [site details](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/sites.md#read-site), [product-family plans](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/product-families.md#list-products-for-product-family), [customers](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md), [subscription creation and lookup](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/subscriptions.md), and [subscription states](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/subscription-state.md).

