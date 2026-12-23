# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi reads the subscription catalog, customers, and subscriptions from Maxio Advanced Billing. Enrollment uses Maxio's remittance collection method, which creates invoices without collecting a card at signup. The plans endpoint lists products from the configured family that are available through this enrollment flow. [Maxio subscription API](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription)

### Verify with the sandbox

1. Load the supplied sandbox credentials into the PublicApi development secret store from PowerShell.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   Set the optional `Maxio:BaseUrl` setting to override the address derived from the subdomain. PublicApi preserves any path prefix on the override.

2. From the repository root, start PublicApi. The `PublicApi` launch profile uses the assigned HTTPS port, currently `55003`.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In PublicApi Swagger at `https://localhost:55003/swagger`, call `POST /api/authenticate` with the seeded demo username `demouser@microsoft.com` and password `Pass@word1`. In **Authorize**, enter `Bearer <token>` using the returned token.
4. Call `GET /api/subscription-plans` and find `eshop-pro` at 29900 cents per month or `basic-plan` at 2900 cents per month.
5. Call `POST /api/subscriptions` with `{"productHandle":"eshop-pro"}`. Expect `201 Created` with the plan, recurring amount, currency, state, and next billing date. Repeat the request and expect `200 OK` with the same subscription ID. If Maxio is still creating the subscription, PublicApi returns `202 Accepted` with a `Retry-After` header. Repeat the same request after that delay.
6. Call `GET /api/my-subscriptions` and confirm the same subscription appears once for the signed-in account. Repeat steps 5 and 6 with `basic-plan` to verify enrollment in a different plan.

Maxio references bind customers to their immutable ASP.NET Identity user ID and allow one enrollment per user, product family, and product handle. Replaying an enrollment returns the subscription's current Maxio state. The integration uses the account email and the display name `eShopOnWeb Shopper` when creating a Maxio customer because eShopOnWeb Identity stores no first or last name.

The in-memory development database creates new user IDs at restart. Use persistent Identity storage to retain account access to subscriptions across restarts.

