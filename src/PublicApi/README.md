# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing for the subscription catalog, customers, and
subscriptions. The catalog exposes active plans in the configured product family
that support signup without a payment profile. Maxio collects payment by invoice
remittance on Relationship Invoicing sites and by invoice on legacy Statements
sites. The subscription response includes the recurring product price in cents,
the currency, the current billing state, and the next scheduled billing date supplied
by Maxio.

Each account and plan pair has one enrollment reference. A repeated signup
returns that enrollment's current Maxio state and price. Maxio's unique references
also cover simultaneous requests and retries after a connection failure. If Maxio
is still processing signup, PublicApi returns `202 Accepted` with the pending state
and links to the account endpoint. Use a persistent Identity database when account
IDs must survive restarts. The in-memory
demo creates fresh account IDs at each startup, while Maxio retains its records.

### Run and verify against the sandbox

1. Load the sandbox credentials into PublicApi's user-secrets from the workspace root.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   `Maxio:BaseUrl` optionally supplies the HTTP client base address. Use a
   trailing slash if the override includes a path prefix. Deployment can supply
   the same settings through standard .NET configuration, such as
   `Maxio__ApiKey` and `Maxio__ProductFamilyHandle`.

2. Start PublicApi with its assigned launch profile.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `/swagger` on the PublicApi HTTPS URL shown at startup. Send
   `POST /api/authenticate` with the seeded demo shopper, using
   `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. Copy
   the response token and enter `Bearer <token>` in Swagger's **Authorize** dialog.
4. Call `GET /api/subscription-plans`. The seeded Basic and Pro plans should
   show 2,900 and 29,900 USD cents per month.
5. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect
   `201 Created` with the plan, price, `active` state, and next billing date.
   Repeat the request and expect `200 OK` with the same subscription ID.
6. Call `GET /api/my-subscriptions` and confirm the same ID and billing details
   appear in the account.

The wire contract follows Maxio's official .NET SDK reference for
[product families](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/product-families.md),
[products](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/products.md),
[customers](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md),
and [subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/subscriptions.md).
Maxio documents its invoice behavior in
[How Invoices Are Generated](https://docs.maxio.com/billing/invoicing/overview/understand-how-invoices-are-generated).

