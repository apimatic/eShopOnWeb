# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing for the plan catalog, customers, subscription status, and recurring invoices. All three subscription endpoints require a PublicApi bearer token.

| Endpoint | Result |
| --- | --- |
| `GET /api/subscription-plans` | Lists available plans from the configured family, with price in cents, currency, and billing interval. |
| `POST /api/subscriptions` | Accepts `planHandle` and optional `firstName` and `lastName` for the billing contact. Returns `201` for a new enrollment or `200` with the existing subscription when repeated. |
| `GET /api/my-subscriptions` | Returns the signed-in shopper's plan subscriptions with their Maxio IDs, prices in cents, currencies, states, and next billing dates. |

Maxio enforces unique customer and subscription references derived from the Identity user ID and, for enrollment, the plan handle. Each shopper can enroll once per plan. A duplicate request returns the existing subscription. If Maxio is still processing signup after a brief confirmation check, the POST returns `202` with state `pending`. Check `GET /api/my-subscriptions` for its latest state. Cardless enrollment uses Maxio invoice collection. With the in-memory database, restarting PublicApi reseeds demo accounts with new user IDs, so keep the same process running throughout verification.

### Verify against the sandbox

1. On a fresh checkout, load the supplied sandbox variables into PublicApi user-secrets from the repository root.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

2. Start PublicApi with its assigned HTTPS launch profile and in-memory databases.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `/swagger` at the HTTPS address printed by PublicApi. Call `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. In Swagger's **Authorize** dialog, enter `Bearer ` followed by the returned `token`.

4. Call `GET /api/subscription-plans` and find `eshop-pro` at `29900` cents per month and `basic-plan` at `2900` cents per month. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro","firstName":"Demo","lastName":"Shopper"}` and check for `201`, `active`, and a populated `nextBillingAt`.

5. Repeat the POST and check for `200` and the same `id`. Call `GET /api/my-subscriptions` and confirm the subscription appears once with that ID. The same steps work for `basic-plan`.

`Maxio:BaseUrl` optionally supplies the full API base address, including any path prefix. The default address uses `Maxio:Subdomain`. For deployments outside Development, set a private `Jwt:SigningKey` of at least 32 bytes before enabling billing. Configure the same signing key in Web if it issues tokens for this PublicApi deployment.

Maxio's official SDK documents the [product-family API](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/product-families.md), [customer references and subscription listing](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md), and [subscription creation and lookup](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/subscriptions.md).

