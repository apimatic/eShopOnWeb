# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi reads plans and subscription state from Maxio Advanced Billing. All three routes require a JWT from `POST /api/authenticate` that identifies the shopper by their Identity user ID.

| Method and route | Behavior |
| --- | --- |
| `GET /api/subscription-plans` | Lists cardless, unarchived plans in the configured product family with price in cents, currency, and billing interval. |
| `POST /api/subscriptions` | Accepts `{"planHandle":"eshop-pro"}`. Returns `201` for an enrollment and `200` with the existing subscription for a repeat request for the same account and plan. |
| `GET /api/my-subscriptions` | Returns the authenticated shopper's subscriptions with plan, recurring price, currency, state, and the next scheduled assessment from Maxio. |

Maxio enforces unique customer references derived from Identity user IDs and unique subscription references derived from the account and plan handle. Basic and Pro can coexist on one account. Enrollment uses Maxio invoice collection so the customer can subscribe without providing a payment method. The API sends the account email to Maxio and uses a generic contact name because the eShopOnWeb account only captures email.

### Verify in the sandbox

1. Load the supplied sandbox variables into PublicApi user secrets. Run this from the repository root in PowerShell. `Maxio:BaseUrl` is optional. When configured, its address takes precedence over the one derived from `Maxio:Subdomain`.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

2. Run PublicApi and open `/swagger` on the HTTPS URL shown in the startup output. The launch profile uses the assigned PublicApi ports.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In Swagger, call `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. Select **Authorize** and enter `Bearer ` followed by the returned token.
4. Call `GET /api/subscription-plans`. Choose the Pro handle for USD 299/month or the Basic handle for USD 29/month from the response.
5. Send the chosen handle as `planHandle` to `POST /api/subscriptions`. Check the `active` state and `nextBillingAt`. Repeat the request and confirm it returns `200` with the same `id`.
6. Call `GET /api/my-subscriptions` and confirm the same `id` appears. Authenticate as `admin@microsoft.com` with the seeded password and repeat the list request to verify account isolation.

Keep the same PublicApi process running for the walkthrough. Each in-memory restart recreates the demo Identity user IDs. Maxio retains its billing records, and applications with a persistent Identity store keep the same user-to-customer references across restarts.

### Maxio API references

- Site currency and catalog discovery. [Read Site](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/sites/read-site) · [List Products for Product Family](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/product-families/list-products-for-product-family)
- Customer creation, reference lookup, and account reads. [Create Customer](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/create-customer) · [Read Customer by Reference](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/read-customer-by-reference) · [List Customer Subscriptions](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/list-customer-subscriptions)
- Enrollment and retry reconciliation. [Create Subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription) · [Find Subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/find-subscription) · [Maxio’s .NET SDK and authentication example](https://github.com/maxio-com/ab-dotnet-sdk)

