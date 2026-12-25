# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

Subscriptions run alongside basket checkout. The PublicApi endpoints use JWT bearer tokens, not the storefront cookie. Maxio owns the product catalog and subscription state; no local billing tables or migrations are required.

| Endpoint | What to expect |
| --- | --- |
| `GET /api/subscription-plans` | Cardless, non-archived products from the configured family, with recurring price in cents, site currency, and billing interval. |
| `POST /api/subscriptions` | Send `{ "productHandle": "<handle from the plan list>" }`. `201` creates the enrollment, `200` returns the same enrollment on replay, and `404` means the plan isn't available. |
| `GET /api/my-subscriptions` | Lists the signed-in shopper's subscriptions from Maxio. A shopper with no billing history gets `[]`. |

The subscription receipt includes the plan, base recurring price and currency, Maxio state, and `nextBillingAt` (the next Maxio assessment, if scheduled). It is not a projected invoice total; it does not include usage, discounts, or taxes. The API never accepts a caller-supplied customer ID or payment instrument. Only the product's default price is offered; configure the family for cardless enrollment to use this flow.

### Verify with the sandbox

1. From the repository root, save the provided sandbox credentials to the **PublicApi** user-secrets store. Do not run `user-secrets list` in shared logs. `MAXIO_ENVIRONMENT` is an operational label, not a routing setting: the key and subdomain select the site. Verify the selected site is in test mode before subscribing.

   ```bash
   dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
   ```

   `Maxio:BaseUrl` is optional. When supplied, its URI is used as the base instead of deriving `https://<subdomain>.chargify.com/`; an optional path prefix is preserved. Use a trusted HTTPS address outside local tests.

2. Check/trust the local HTTPS certificate and start only PublicApi. The `PublicApi` profile uses HTTPS on `localhost:56783` in this checkout. If using an assigned port block with a different profile, bind to an HTTPS port within that block.

   ```bash
   dotnet dev-certs https --check --trust
   DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `https://localhost:56783/swagger`. Call `POST /api/authenticate` with the local demo login (`demouser@microsoft.com` / `Pass@word1`), then use Swagger's **Authorize** button with `Bearer <token>`. Unauthenticated subscription requests return `401`.
4. Call `GET /api/subscription-plans`. In the seeded sandbox, Pro is `29900` cents per month and Basic is `2900` cents per month, both in `USD`. Use a handle from the response, not a numeric Maxio ID. Call `POST /api/subscriptions` with that handle; check the receipt for the price, `active` state and next billing date. Submit the same request again and check that the ID is unchanged. Call `GET /api/my-subscriptions` and confirm the enrollment appears exactly once.

Use a test identity with a non-deliverable address if sandbox email notifications are enabled. The in-memory identity store generates new user IDs after restart, so local demo logins do not rediscover subscriptions created in a prior run. Use a durable identity store for durable ownership.

### Deployment and duplicate handling

Set a private `Jwt:SigningKey` (at least 32 bytes of high-entropy material, from a secret store) outside Development. Set the same key on Web if it needs to mint tokens accepted by PublicApi. The public demo key cannot authorize billing. In Development with Maxio configured and no explicit JWT key, PublicApi generates a process-local key; obtain a new token after each restart. Before connecting a live billing site, set `Identity:SeedDemoUsers=false` on both hosts and remove any demo accounts from the identity store. Disabling seeding does not remove existing accounts.

A customer is linked to the immutable eShop identity ID, not to a mutable email or user name. Maxio's unique references link a shopper to one customer and a shopper/plan pair to one enrollment, even across API instances. The create-subscription request also uses Maxio's `uniqueness_token` to suppress concurrent retries. If Maxio reports a duplicate but the receipt is not yet visible, the API returns `409`; retry the same plan rather than sending a different one. Replaying an enrollment does not change its state or reactivate a canceled subscription.

Maxio contract references: [authentication](https://developers.maxio.com/http/getting-started/authentication), [family products](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/product-families/list-products-for-product-family), [site currency](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/sites/read-site), [customer references](https://docs.maxio.com/billing/subscriptions/customers/customer-fields-reference), [customer lookup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/read-customer-by-reference), [customer creation](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/create-customer), [subscription creation](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), [subscription lookup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/find-subscription), [subscription listing](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/list-subscriptions), and [duplicate prevention](https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention).

