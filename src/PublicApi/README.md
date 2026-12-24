# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions (Maxio Advanced Billing)

PublicApi reads `Maxio:ApiKey`, `Maxio:Subdomain` and `Maxio:ProductFamilyHandle` from .NET configuration. In Development, use the PublicApi project's user-secrets. The environment variables `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_DEFAULT_PRODUCT_FAMILY` serve as fallbacks. Do not put credentials in the repo. An optional `Maxio:BaseUrl` replaces the subdomain-based US API address, including any path prefix. Only point it at a trusted server: it receives the API key. Use HTTPS except for loopback testing. `MAXIO_ENVIRONMENT` describes the region, not whether the site is a sandbox; use a test site's credentials.

### Verify in Swagger

1. From the repo root in Bash run `UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet run --project src/PublicApi --launch-profile PublicApi`. Open `/swagger` on the printed HTTPS address.
2. `POST /api/authenticate` with the seeded `demouser@microsoft.com` username and the demo password in `src/ApplicationCore/Constants/AuthorizationConstants.cs`. Copy `token` into **Authorize** as `Bearer <token>`. The storefront cookie is not sufficient.
3. `GET /api/subscription-plans` lists non-archived plans by handle in the configured family. Price is integer cents in the site's currency per `interval` and `intervalUnit`.
4. `POST /api/subscriptions` with `{"productHandle":"<one of the returned handles>"}`. This creates an actual **sandbox** subscription. Expect `201` with `subscription.id`, `plan`, `state` and `nextBillingDate` (Maxio's next assessment, including any UTC offset; nullable). Repeat the request: expect `200` with the same ID. An unknown or archived plan returns `404` without creating a customer.
5. `GET /api/my-subscriptions` returns the current Maxio subscriptions for that account and family. Confirm the same ID occurs once. Subscription prices use the subscribed version, which can differ from today's catalog. Stop the app with Ctrl+C.

### Billing semantics

- The site must support Relationship Invoicing. Enrollment uses **remittance**: Maxio issues recurring invoices for manual payment. There is no card capture or automatic card charge. An active subscription does not prove an invoice is paid.
- Only the handle comes from the request. Identity supplies the account ID and email. Because eShop has no personal-name fields, new Maxio customers use the display label `eShop Shopper`. A unique reference derived from the Identity ID links the records; email is not a lookup key. Use persistent Identity storage for durable accounts. The in-memory demo generates new account IDs after restart.
- One enrollment per user and product handle. Retries, including after an uncertain upstream response, use the same unique subscription reference. A replay returns the existing state, not a reactivation or another purchase. Different plans are independent. Do not repurpose handles. Subscription lifecycle changes remain in Maxio; reads do not rely on a local projection.
- Integration tests use an isolated HTTP handler, not the sandbox: `dotnet test tests/PublicApiIntegrationTests`.

Maxio references: [product family listing](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/list-products-for-product-family-input.md), [customers and customer subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md), [subscription creation](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), [reference uniqueness](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions), [subscription fields](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/subscription.md).

