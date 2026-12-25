# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Subscriptions are independent of the storefront basket, orders, and checkout. All three routes require a **PublicApi bearer token**, not the storefront cookie.

| Route | Result |
| --- | --- |
| `GET /api/subscription-plans` | Non-archived plans in the configured family that do not require a card, with stable handles, recurring price in cents, currency, and billing interval. |
| `POST /api/subscriptions` | Send `{"planHandle":"eshop-pro"}` (or another handle from the list). `201` creates an enrollment; `200` returns the existing enrollment for this account and plan. Both return the Maxio subscription ID, plan, recurring product price, currency, state, and next billing date. An unavailable handle returns `404`. |
| `GET /api/my-subscriptions` | This account's plan subscriptions from Maxio, or `[]` if it has none. Component-only subscriptions and failed signups are not listed. |

Cardless signup uses Maxio invoice collection (`remittance` for Relationship Invoicing, `invoice` for legacy sites), not an automatic card charge. Maxio issues and manages the invoices. The price shown is the recurring **product price**, not a total including tax, components, or other adjustments. This flow does not capture cards, record metered usage, cancel plans, or reactivate canceled subscriptions.

### Verify against the sandbox

1. Populate PublicApi **user secrets** from the provided sandbox environment. In Bash, the keys are:
   ```bash
   dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
   ```
   Do not enable shell tracing or share the command output. `Maxio:BaseUrl` is optional and replaces the derived `https://{subdomain}.chargify.com` base, including any path prefix. Use HTTPS (loopback HTTP is supported for local testing). The sandbox is selected by the supplied site credentials, not by a hard-coded environment or catalog ID.
2. Check the development certificate with `dotnet dev-certs https --check --trust`. Start only the PublicApi host:
   ```bash
   UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi --launch-profile PublicApi
   ```
   Use its printed HTTPS address and open `/swagger`. The launch profile uses the assigned ports in the provisioned environment. If ASP.NET Core 8 is missing and a newer runtime is installed, set `DOTNET_ROLL_FORWARD=Major`.
3. In Swagger, call `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. Click **Authorize** and enter `Bearer ` followed by the returned `token`.
4. Call `GET /api/subscription-plans`. Verify Pro is 29,900 cents monthly and Basic is 2,900 cents monthly. Submit Pro twice (or send two requests concurrently with the same token); expect one enrollment and the same subscription ID on replay. Verify the state and next billing date. Repeat with Basic to verify the alternate plan.
5. Call `GET /api/my-subscriptions` and check both enrollments. Sign in as the seeded admin with the same demo password and verify that the shopper's subscriptions aren't visible. Stop the host when finished. In-memory Identity generates new account IDs on restart, so the old Maxio sandbox enrollments still exist but won't appear for the newly seeded account.

The automated API tests use a fake Maxio HTTP transport and do not need sandbox credentials. Run the solution suite in the provisioned environment with:

```bash
ASPNETCORE_ENVIRONMENT=Testing DOTNET_ENVIRONMENT=Testing ASPNETCORE_URLS=http://localhost UseOnlyInMemoryDatabase=true dotnet test eShopOnWeb.sln
```

### Operation and provider contract

Maxio is the system of record; there is no local subscription cache or mapping table. The app uses the immutable Identity user ID for the customer reference and a deterministic subscription reference for each account/plan pair. A customer reference is unique in Maxio. Concurrent subscription creates use the same Maxio `uniqueness_token`, and the API confirms duplicate responses by reading the subscription, not by issuing another create. Maxio's duplicate-token window is finite and scoped to the site and API credentials; don't rotate the key with signups in flight or treat an unresolved write as proof that signup failed. Maxio does not document a permanent uniqueness guarantee for subscription references.

Outside Development, configure a high-entropy `Authentication:JwtSigningKey` (at least 32 bytes) to enable billing. If the Web host issues bearer tokens, configure the same value there. Use persistent Identity storage, HTTPS, and non-demo accounts for deployment.

Official references: [authentication](https://developers.maxio.com/http/getting-started/authentication), [site](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/sites/read-site), [product-family catalog](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/product-families/list-products-for-product-family), [customer creation](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/create-customer) and [reference lookup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/read-customer-by-reference), [subscription creation](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), [reference lookup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/find-subscription) and [customer subscription list](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/list-customer-subscriptions), and [duplicate prevention](https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention).

